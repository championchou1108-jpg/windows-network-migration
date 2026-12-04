using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Security.Cryptography;
using System.Threading;

internal static class NativeRuntime
{
    private const string PackageFamily = "OpenAI.Codex_2p2nqsd0c76g0";
    private static readonly string Cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "OpenAI", "Codex", "bin");

    public static string Resolve(out bool desktopOwner)
    {
        string package = FindDesktopAncestor();
        desktopOwner = package != null;
        if (package == null) package = FindRunningDesktop() ?? FindRegisteredPackage();
        if (package == null) return null;

        string bundled = Path.Combine(package, "app", "resources", "codex.exe");
        if (!File.Exists(bundled)) return null;
        return EnsureCached(bundled, Cache);
    }

    private static string FindDesktopAncestor()
    {
        var parents = new Dictionary<int, KeyValuePair<int, string>>();
        try
        {
            using (var query = new ManagementObjectSearcher("SELECT ProcessId, ParentProcessId, ExecutablePath FROM Win32_Process"))
            using (var processes = query.Get())
            {
                foreach (ManagementObject process in processes)
                    using (process)
                        parents[Convert.ToInt32(process["ProcessId"])] = new KeyValuePair<int, string>(
                            Convert.ToInt32(process["ParentProcessId"]), process["ExecutablePath"] as string);
            }
        }
        catch (ManagementException) { return null; }
        catch (UnauthorizedAccessException) { return null; }

        int pid;
        using (var current = Process.GetCurrentProcess()) pid = current.Id;
        KeyValuePair<int, string> row;
        for (int depth = 0; depth < 12 && parents.TryGetValue(pid, out row); depth++)
        {
            var package = DesktopPackage(row.Value);
            if (package != null) return package;
            if (row.Key == pid) break;
            pid = row.Key;
        }
        return null;
    }

    private static string FindRunningDesktop()
    {
        var running = Process.GetProcessesByName("ChatGPT");
        try
        {
            foreach (var process in running)
            {
                try
                {
                    var package = DesktopPackage(process.MainModule.FileName);
                    if (package != null) return package;
                }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
            }
            return null;
        }
        finally { foreach (var process in running) process.Dispose(); }
    }

    private static string DesktopPackage(string image)
    {
        if (String.IsNullOrEmpty(image) || !String.Equals(Path.GetFileName(image), "ChatGPT.exe", StringComparison.OrdinalIgnoreCase)) return null;
        var parent = Directory.GetParent(image);
        if (parent == null || !String.Equals(parent.Name, "app", StringComparison.OrdinalIgnoreCase)) return null;
        return parent.Parent == null ? null : TrustedPackage(parent.Parent.FullName);
    }

    private static string TrustedPackage(string path)
    {
        if (String.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path)) return null;
        var directory = new DirectoryInfo(path);
        if (directory.Parent == null || !String.Equals(directory.Parent.Name, "WindowsApps", StringComparison.OrdinalIgnoreCase) ||
            !directory.Name.StartsWith("OpenAI.Codex_", StringComparison.OrdinalIgnoreCase) ||
            !directory.Name.EndsWith("_2p2nqsd0c76g0", StringComparison.OrdinalIgnoreCase)) return null;
        return directory.FullName;
    }

    private static string FindRegisteredPackage()
    {
        string shell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(shell)) return null;
        string command = "(Get-AppxPackage -Name OpenAI.Codex | Where-Object PackageFamilyName -EQ '" +
            PackageFamily + "' | Sort-Object Version -Descending | Select-Object -First 1).InstallLocation";
        var start = new ProcessStartInfo(shell, "-NoProfile -NonInteractive -Command \"" + command + "\"")
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        };
        using (var process = Process.Start(start))
        {
            if (!process.WaitForExit(8000))
            {
                try { process.Kill(); } catch (InvalidOperationException) { }
                return null;
            }
            return process.ExitCode == 0 ? TrustedPackage(process.StandardOutput.ReadToEnd().Trim()) : null;
        }
    }

    internal static string EnsureCached(string bundled, string cache)
    {
        string resources = Path.GetDirectoryName(bundled);
        var names = new List<string> { "codex.exe" };
        names.AddRange(new[] { "codex-code-mode-host.exe", "codex-command-runner.exe", "codex-windows-sandbox-setup.exe" }
            .Where(name => File.Exists(Path.Combine(resources, name))));
        Directory.CreateDirectory(cache);
        using (var sha = SHA256.Create())
        {
            var hashes = names.ToDictionary(name => name, name => Hash(sha, Path.Combine(resources, name)));
            var sizes = names.ToDictionary(name => name, name => new FileInfo(Path.Combine(resources, name)).Length);
            string cached = FindMatchingCache(cache, sha, hashes, sizes);
            if (cached != null) return cached;
            string key = BitConverter.ToString(hashes["codex.exe"], 0, 8).Replace("-", "");
            using (var gate = new Mutex(false, @"Local\OpenAIProxyMonitor.Runtime." + key))
            {
                // Each publisher has its own staging and final paths. A suspended publisher
                // must not block every desktop startup waiting for the shared cache.
                bool ownsGate;
                try { ownsGate = gate.WaitOne(TimeSpan.FromSeconds(3)); }
                catch (AbandonedMutexException) { ownsGate = true; }
                try
                {
                    cached = FindMatchingCache(cache, sha, hashes, sizes);
                    if (cached != null) return cached;
                    string generation = "capture-" + key + "-" + Guid.NewGuid().ToString("N");
                    string staging = Path.Combine(cache, "." + generation);
                    string final = Path.Combine(cache, generation);
                    Directory.CreateDirectory(staging);
                    try
                    {
                        foreach (string name in names)
                        {
                            string copy = Path.Combine(staging, name);
                            File.Copy(Path.Combine(resources, name), copy);
                            if (!hashes[name].SequenceEqual(Hash(sha, copy)))
                                throw new IOException("The installed Codex runtime changed during copying.");
                        }
                        Directory.Move(staging, final);
                        return Path.Combine(final, "codex.exe");
                    }
                    finally
                    {
                        if (Directory.Exists(staging))
                        {
                            foreach (string name in names)
                            {
                                string copy = Path.Combine(staging, name);
                                if (File.Exists(copy)) { File.SetAttributes(copy, FileAttributes.Normal); File.Delete(copy); }
                            }
                            Directory.Delete(staging);
                        }
                    }
                }
                finally { if (ownsGate) gate.ReleaseMutex(); }
            }
        }
    }

    private static string FindMatchingCache(string cache, HashAlgorithm sha, Dictionary<string, byte[]> hashes,
        Dictionary<string, long> sizes)
    {
        foreach (var dir in new DirectoryInfo(cache).GetDirectories().Where(d => !d.Name.StartsWith("."))
            .OrderByDescending(d => d.LastWriteTimeUtc))
        {
            try
            {
                bool matches = sizes.All(pair => {
                    var file = new FileInfo(Path.Combine(dir.FullName, pair.Key));
                    return file.Exists && file.Length == pair.Value;
                }) && hashes.All(pair => pair.Value.SequenceEqual(Hash(sha, Path.Combine(dir.FullName, pair.Key))));
                if (matches) return Path.Combine(dir.FullName, "codex.exe");
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return null;
    }

    private static byte[] Hash(HashAlgorithm algorithm, string path)
    {
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            return algorithm.ComputeHash(stream);
    }
}
