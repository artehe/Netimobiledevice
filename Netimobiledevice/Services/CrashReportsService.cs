using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Netimobiledevice.Lockdown;
using Netimobiledevice.NotificationProxy;
using Netimobiledevice.Plist;
using Netimobiledevice.Services.Afc;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Netimobiledevice.Services;

/// <summary>
/// Manage crash reports stored on a device.
/// </summary>
public sealed class CrashReportsService : IAsyncDisposable {
    public const string AppstoredPath = "/com.apple.appstored";
    public const string SysdiagnoseDir = "DiagnosticLogs/sysdiagnose";

    public const string LockdownCopyMobileName = "com.apple.crashreportcopymobile";
    public const string LockdownCrashMoverName = "com.apple.crashreportmover";

    public const string RemoteCopyMobileName = "com.apple.crashreportcopymobile.shim.remote";
    public const string RemoteCrashMoverName = "com.apple.crashreportmover.shim.remote";

    private static readonly IReadOnlyList<string> InProgressSysdiagnoseExtensions = [".tmp", ".tar.gz"];
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);
    /// <summary>On iOS 17, we need to wait for a moment before trying to fetch the sysdiagnose archive.</summary>
    private static readonly TimeSpan SysdiagnoseDelay = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan SysdiagnoseInProgressMaxTtl = TimeSpan.FromSeconds(600);

    private readonly AfcService _afc;
    private readonly LockdownServiceProvider _lockdown;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;

    public string CopyMobileServiceName { get; }
    public string CrashMoverServiceName { get; }

    public CrashReportsService(
        LockdownServiceProvider lockdown,
        ILogger? logger = null,
        TimeProvider? timeProvider = null
    ) {
        _lockdown = lockdown;
        _logger = logger ?? NullLogger.Instance;
        _time = timeProvider ?? TimeProvider.System;

        if (lockdown is LockdownClient) {
            CopyMobileServiceName = LockdownCopyMobileName;
            CrashMoverServiceName = LockdownCrashMoverName;
        }
        else {
            CopyMobileServiceName = RemoteCopyMobileName;
            CrashMoverServiceName = RemoteCrashMoverName;
        }

        _afc = new AfcService(lockdown, CopyMobileServiceName, logger);
    }

    private async Task<string> GetNewSysdiagnoseFilenameAsync(long? endTimestamp, CancellationToken cancellationToken) {
        HashSet<string> excludedTempFiles = new HashSet<string>(StringComparer.Ordinal);
        while (true) {
            try {
                foreach (string filename in await _afc.ListDirectoryAsync(SysdiagnoseDir, cancellationToken)) {
                    // Search for an IN_PROGRESS archive
                    if (excludedTempFiles.Contains(filename) || !filename.Contains("IN_PROGRESS_", StringComparison.Ordinal)) {
                        continue;
                    }

                    foreach (string ext in InProgressSysdiagnoseExtensions) {
                        if (!filename.EndsWith(ext, StringComparison.Ordinal)) {
                            continue;
                        }

                        DateNode deviceNow = await _lockdown.GetDateAsync();
                        AfcFileInfo stat = await _afc.StatAsync($"{SysdiagnoseDir}/{filename}", cancellationToken);
                        TimeSpan delta = deviceNow.Value - stat.MTime;

                        // Ignores IN_PROGRESS sysdiagnose files older than the defined time to live
                        if (delta < SysdiagnoseInProgressMaxTtl) {
                            if (_logger.IsEnabled(LogLevel.Debug)) {
                                _logger.LogDebug("Detected in progress sysdiagnose {Filename}", filename);
                            }

                            string baseName = filename[..filename.IndexOf(ext, StringComparison.Ordinal)]
                                .Replace("IN_PROGRESS_", "", StringComparison.Ordinal);
                            return $"{SysdiagnoseDir}/{baseName}.tar.gz";
                        }

                        _logger.LogWarning("Old sysdiagnose temp file ignored {Filename}", filename);
                        excludedTempFiles.Add(filename);
                    }
                }
            }
            catch (AfcException) {
                // Directory may not exist yet; keep polling
            }

            if (IsTimedOut(endTimestamp)) {
                throw new TimeoutException("Timeout finding in-progress sysdiagnose filename");
            }
            await Task.Delay(PollInterval, _time, cancellationToken);
        }
    }

    private bool IsTimedOut(long? endTimestamp) => endTimestamp is long end && _time.GetTimestamp() > end;

    private TimeSpan? RemainingTime(long? endTimestamp) {
        if (endTimestamp is not { } end) {
            return null;
        }
        long remainingTicks = Math.Max(0, end - _time.GetTimestamp());
        return TimeSpan.FromSeconds((double) remainingTicks / _time.TimestampFrequency);
    }

    private async Task WaitForSysdiagnoseToFinishAsync(TimeSpan? timeout, CancellationToken cancellationToken) {
        await using (NotificationProxyService np = new NotificationProxyService(_lockdown, timeout: timeout, logger: _logger)) {
            await np.ConnectAsync(cancellationToken).ConfigureAwait(false);

            await np.NotifyRegisterDispatchAsync(ReceivableNotification.SysDiagnoseStopped, cancellationToken);
            try {
                await foreach (DictionaryNode notification in np.ReceiveNotificationAsync(cancellationToken)) {
                    if (_logger.IsEnabled(LogLevel.Debug)) {
                        _logger.LogDebug("Received {Notification}", notification);
                    }

                    if (notification.TryGetValue("Name", out PropertyNode? notificationNameNode)) {
                        string notificationName = notificationNameNode.AsStringNode().Value;
                        if (notificationName == ReceivableNotification.SysDiagnoseStopped) {
                            await Task.Delay(SysdiagnoseDelay, _time, cancellationToken);
                            break;
                        }
                    }
                }
            }
            catch (NotificationProxyTimeoutException e) {
                throw new TimeoutException("Timeout waiting for sysdiagnose completion", e);
            }
        }
    }

    /// <summary>
    /// Delete all crash reports under a path.
    /// <para>
    /// Lists the immediate children of <paramref name="path"/> and removes each recursively. A
    /// <c>com.apple.appstored</c> entry that the device may recreate immediately after deletion is
    /// tolerated; any other item that could not be deleted is treated as an error.
    /// </para>
    /// </summary>
    /// <exception cref="AfcException">If any item other than <c>com.apple.appstored</c> could not be deleted.</exception>
    public async Task ClearAsync(string path = "/", CancellationToken cancellationToken = default) {
        List<string> undeletedItems = [];
        foreach (string filename in await ListAsync(path, depth: 1, cancellationToken)) {
            undeletedItems.AddRange(await _afc.RemoveAsync(filename, force: true, cancellationToken: cancellationToken));
        }

        // special case of file that sometimes created automatically right after delete,
        // and then we can't delete the folder because it's not empty
        if (undeletedItems.Any(item => item != AppstoredPath)) {
            throw new AfcException(
                $"Failed to clear crash reports under '{path}', undeleted items: [{string.Join(", ", undeletedItems)}]");
        }
    }

    /// <summary>Close the underlying AFC connection.</summary>
    public ValueTask DisposeAsync() => _afc.DisposeAsync();

    /// <summary>
    /// Flush pending crash products into the CrashReports directory.
    /// <para>
    /// Connects to the <c>com.apple.crashreportmover</c> service, which moves any pending reports into
    /// the CrashReports directory and acknowledges with a <c>ping</c> once done.
    /// </para>
    /// </summary>
    public async Task FlushAsync(CancellationToken cancellationToken = default) {
        byte[] ackBytes = "ping\0"u8.ToArray();

        await using (IServiceConnection service = await _lockdown.StartLockdownServiceAsync(CrashMoverServiceName, cancellationToken: cancellationToken)) {
            byte[] response = await service.ReceiveAsync(ackBytes.Length, cancellationToken);
            if (!response.AsSpan().SequenceEqual(ackBytes)) {
                throw new AfcException($"Got invalid response: {Convert.ToHexString(response)}");
            }
        }
    }

    /// <summary>Monitor the creation of a newly created sysdiagnose archive and pull it.</summary>
    /// <param name="outPath">Local destination.</param>
    /// <param name="erase">Remove the archive from the device after pulling.</param>
    /// <param name="timeout">Maximum time to wait for the sysdiagnose archive to complete; <c>null</c> waits indefinitely.</param>
    /// <param name="callback">Optional callback that receives the elapsed time so far.</param>
    public async Task GetNewSysdiagnoseAsync(
        string outPath,
        bool erase = true,
        TimeSpan? timeout = null,
        Action<TimeSpan>? callback = null,
        CancellationToken cancellationToken = default
    ) {
        long startTimestamp = _time.GetTimestamp();
        long? endTimestamp = timeout is TimeSpan t
            ? startTimestamp + (long) (t.TotalSeconds * _time.TimestampFrequency)
            : null;

        string sysdiagnoseFilename = await GetNewSysdiagnoseFilenameAsync(endTimestamp, cancellationToken);

        callback?.Invoke(_time.GetElapsedTime(startTimestamp));

        _logger.LogInformation("sysdiagnose tarball creation has been started");
        await WaitForSysdiagnoseToFinishAsync(RemainingTime(endTimestamp), cancellationToken);

        callback?.Invoke(_time.GetElapsedTime(startTimestamp));

        await PullAsync(outPath, entry: sysdiagnoseFilename, erase: erase, cancellationToken: cancellationToken);

        callback?.Invoke(_time.GetElapsedTime(startTimestamp));
    }

    /// <summary>List files and folders in the crash reports directory.</summary>
    /// <param name="path">Path to list, relative to the crash reports directory.</param>
    /// <param name="depth">Listing depth, -1 to list infinitely.</param>
    /// <returns>The listed entries, excluding the root path itself.</returns>
    public async Task<IReadOnlyList<string>> ListAsync(string path = "/", int depth = 1, CancellationToken cancellationToken = default) {
        List<string> result = [];
        await foreach (string item in _afc.EnumerateDirectoryAsync(path, depth, cancellationToken)) {
            result.Add(item);
        }
        return result.Skip(1).ToList(); // skip the root path '/'
    }

    /// <summary>Pull crash reports from the device.</summary>
    /// <param name="outDir">Local directory to pull crash reports to.</param>
    /// <param name="entry">File or folder to pull.</param>
    /// <param name="erase">Whether to erase the original file from the CrashReports directory.</param>
    /// <param name="match">Regex to match against file and directory names to pull.</param>
    public Task PullAsync(
        string outDir,
        string entry = "/",
        bool erase = false,
        string? match = null,
        CancellationToken cancellationToken = default
    ) {
        async ValueTask Callback(string src, string dst) {
            if (_logger.IsEnabled(LogLevel.Information)) {
                _logger.LogInformation("{Src} --> {Dst}", src, dst);
            }
            if (erase) {
                await _afc.RemoveSingleAsync(src, force: true, cancellationToken);
            }
        }

        Regex? matchPattern = match is null ? null : new Regex(match);
        return _afc.PullAsync(
            entry,
            outDir,
            matchPattern,
            Callback,
            ignoreErrors: true,
            cancellationToken: cancellationToken
        );
    }
}
