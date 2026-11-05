using Microsoft.Extensions.Options;

using SharedLib;

using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

#nullable enable

namespace Game;

public sealed class WowProcess : IDisposable
{
    private static readonly string[] defaultProcessNames = [
        "Wow",
        "WowClassic",
        "WowClassicT",
        "Wow-64",
        "WowClassicB",
        // Windows on ARM64 (e.g. WoW running natively inside a Win11 ARM64 VM
        // on Apple Silicon). Match is OrdinalIgnoreCase, so casing is irrelevant.
        "WowClassic-arm64"
    ];

    private readonly Thread thread;
    private readonly CancellationTokenSource cancellationSource;
    private readonly CancellationToken token;
    private int disposed;

    public Version FileVersion { get; private set; }

    public string ClientProduct { get; private set; } = "";

    public int? ClientBuild { get; private set; }

    public string Path { get; private set; }

    private Process process;

    private int id = -1;
    public int Id
    {
        get => id;
        set
        {
            id = value;
            process = Process.GetProcessById(id);
        }
    }

    public string ProcessName => process.ProcessName;

    public IntPtr MainWindowHandle => process.MainWindowHandle;

    public bool IsRunning { get; private set; }

    private WowProcess(CancellationTokenSource cts, int pid = -1)
    {
        cancellationSource = cts;
        token = cts.Token;

        Process? p = Get(pid)
            ?? throw new NullReferenceException(
                $"Unable to find {(pid == -1 ? "any" : $"pid={pid}")} " +
                $"running World of Warcraft process!");

        process = p;
        id = process.Id;
        IsRunning = true;
        (Path, FileVersion, ClientProduct, ClientBuild) = GetProcessInfo();

        thread = new(PollProcessExited);
        thread.Start();
    }

    public WowProcess(CancellationTokenSource cts, IOptions<StartupConfigPid> options) : this(cts, options.Value.Id) { }

    private void PollProcessExited()
    {
        while (!token.IsCancellationRequested)
        {
            process.Refresh();
            if (process.HasExited)
            {
                IsRunning = false;

                Process? p = Get();
                if (p != null)
                {
                    process = p;
                    id = process.Id;
                    IsRunning = true;
                    (Path, FileVersion, ClientProduct, ClientBuild) = GetProcessInfo();
                }
            }

            token.WaitHandle.WaitOne(5000);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        cancellationSource.Cancel();
        if (thread != Thread.CurrentThread)
            thread.Join(1000);
    }

    public static Process? Get(int processId = -1)
    {
        if (processId != -1)
        {
            return Process.GetProcessById(processId);
        }

        Process? fallback = null;
        Process[] processList = Process.GetProcesses();
        for (int i = 0; i < processList.Length; i++)
        {
            Process p = processList[i];
            try
            {
                bool matches = Array.Exists(defaultProcessNames,
                    name => string.Equals(name, p.ProcessName, StringComparison.OrdinalIgnoreCase));
                if (!matches || string.IsNullOrWhiteSpace(WinAPI.ExecutablePath.Get(p)))
                {
                    p.Dispose();
                    continue;
                }

                // Launcher/helper processes may share the executable name. Prefer a
                // readable client with a window, but allow a client still starting up.
                if (p.MainWindowHandle != IntPtr.Zero)
                {
                    fallback?.Dispose();
                    for (int remaining = i + 1; remaining < processList.Length; remaining++)
                        processList[remaining].Dispose();
                    return p;
                }

                if (fallback == null) fallback = p;
                else p.Dispose();
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or System.Management.ManagementException or UnauthorizedAccessException)
            {
                // A process can exit or deny access while the list is inspected.
                p.Dispose();
            }
        }

        return fallback;
    }

    private (string path, Version version, string product, int? build) GetProcessInfo()
    {
        string path = WinAPI.ExecutablePath.Get(process);
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException(
                $"Unable to read executable path for World of Warcraft process pid={process.Id}. " +
                "The process may have exited or access may have been denied.");
        }

        var exePath = System.IO.Path.Join(path, process.ProcessName + ".exe");
        if (!File.Exists(exePath))
        {
            throw new FileNotFoundException($"World of Warcraft executable was not found for pid={process.Id}.", exePath);
        }
        FileVersionInfo info = FileVersionInfo.GetVersionInfo(exePath);

        if (info.FileMajorPart > 0)
        {
            Version v = new(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart);

            v = CorrectVersion(v);

            WowClientBuildInfo? buildInfo = WowClientBuildInfo.Read(path, v);
            return (path, v, buildInfo?.Product ?? "", buildInfo?.Build);
        }

        WowClientBuildInfo? fallbackBuildInfo = WowClientBuildInfo.Read(path);
        return (path, new Version(), fallbackBuildInfo?.Product ?? "", fallbackBuildInfo?.Build);
    }

    // Blizzard occasionally ships executables with broken file versions
    // where FileMajorPart encodes realMajor*100+realMinor (e.g. 115 means
    // Major=1, Minor=15), FileMinorPart is the real Build, and
    // FileBuildPart*10+FilePrivatePart gives the real Revision.
    private static Version CorrectVersion(Version v)
    {
        if (v.Major < 100)
            return v;

        return new Version(
            v.Major / 100,
            v.Major % 100,
            v.Minor,
            v.Build * 10 + v.Revision);
    }
}
