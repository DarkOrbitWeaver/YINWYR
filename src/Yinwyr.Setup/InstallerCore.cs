using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.Win32;

namespace Yinwyr.Setup;

internal sealed record InstallProgress(string Activity, int Done, int Total);

internal sealed record SetupPaths(string AppDir, string DataDir, string ShortcutPath, string DesktopShortcutPath, string UninstallKey, string RunningMutex)
{
    internal string Executable => Path.Combine(AppDir, "Yinwyr.Desktop.exe");
    internal string Uninstaller => Path.Combine(AppDir, "Uninstall.exe");

    internal static SetupPaths Default()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        return new SetupPaths(
            Path.Combine(local, "Programs", "YINWYR"),
            Path.Combine(local, "YINWYR"),
            Path.Combine(programs, "YINWYR.lnk"),
            Path.Combine(desktop, "YINWYR.lnk"),
            @"Software\Microsoft\Windows\CurrentVersion\Uninstall\DarkOrbitWeaver.YINWYR",
            @"Local\YINWYR.Running");
    }
}

[SupportedOSPlatform("windows")]
internal static class InstallerCore
{
    internal const string PayloadResource = "Yinwyr.Setup.payload.zip";
    internal const string ManifestResource = "Yinwyr.Setup.manifest.txt";
    internal const string DefaultVersion = "0.1.0-beta.2";
    private const int MaxPayloadEntries = 1024;
    private const long MaxExpandedPayloadBytes = 512L * 1024 * 1024;

    internal static string ReadVersion()
    {
        try
        {
            if (ReadManifest() is { } manifest) return manifest.Version;
        }
        catch (InvalidDataException) { }
        var attr = typeof(InstallerCore).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return string.IsNullOrWhiteSpace(attr) ? DefaultVersion : attr.Split('+')[0];
    }

    internal static bool HasEmbeddedPayload()
    {
        using var stream = typeof(InstallerCore).Assembly.GetManifestResourceStream(PayloadResource);
        return stream is not null;
    }

    internal sealed record PayloadManifest(string Version, Dictionary<string, string> Files);

    internal static PayloadManifest? ReadManifest()
    {
        using var stream = typeof(InstallerCore).Assembly.GetManifestResourceStream(ManifestResource);
        if (stream is null) return null;
        if (stream.Length > 256 * 1024) throw new InvalidDataException("Setup manifest is too large.");
        using var reader = new StreamReader(stream);
        string? version = reader.ReadLine()?.Trim();
        if (string.IsNullOrWhiteSpace(version)) throw new InvalidDataException("Setup version is missing.");
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (reader.ReadLine() is { } line)
        {
            int sep = line.IndexOf('|');
            if (sep != 64 || !line.AsSpan(0, sep).ToString().All(Uri.IsHexDigit))
                throw new InvalidDataException("Setup manifest contains an invalid hash.");
            string path = NormalizePayloadPath(line[(sep + 1)..]);
            if (files.Count >= MaxPayloadEntries || !files.TryAdd(path, line[..sep]))
                throw new InvalidDataException("Setup manifest has too many files or a duplicate path.");
        }
        if (!files.ContainsKey("Yinwyr.Desktop.exe") || files.ContainsKey("Uninstall.exe"))
            throw new InvalidDataException("Setup manifest has an invalid executable set.");
        return new PayloadManifest(version, files);
    }

    internal static bool IsAppRunning(string mutexName)
    {
        if (!Mutex.TryOpenExisting(mutexName, out var existing)) return false;
        existing.Dispose();
        return true;
    }

    internal static void Install(SetupPaths paths, IProgress<InstallProgress> progress, CancellationToken ct,
        bool createStartMenu = true, bool createDesktop = true)
    {
        if (IsAppRunning(paths.RunningMutex))
            throw new IOException("Close YINWYR before installing or updating.");

        string appFull = Path.GetFullPath(paths.AppDir);
        string stageDir = appFull + ".staging";
        string backupDir = appFull + ".previous";
        EnsureNotReparsePoint(appFull);
        if (!Directory.Exists(appFull) && Directory.Exists(backupDir))
        {
            // A crash between the two renames leaves the last install here.
            EnsureNotReparsePoint(backupDir);
            Directory.Move(backupDir, appFull);
        }

        var manifest = ReadManifest() ?? throw new InvalidDataException("Setup payload manifest is missing.");
        CheckInstalledVersion(paths, manifest.Version);
        using var zipStream = typeof(InstallerCore).Assembly.GetManifestResourceStream(PayloadResource)
            ?? throw new InvalidDataException("Setup payload archive is missing.");
        progress.Report(new("Checking files...", 0, manifest.Files.Count + 2));
        if (Directory.Exists(stageDir)) RemoveTreeSafe(stageDir);
        Directory.CreateDirectory(stageDir);

        try
        {
            int done = 0;
            using (var zip = new ZipArchive(zipStream, ZipArchiveMode.Read))
            {
                if (zip.Entries.Count > MaxPayloadEntries) throw new InvalidDataException("Setup archive has too many entries.");
                long remainingBytes = MaxExpandedPayloadBytes;
                var extracted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                byte[] buffer = new byte[64 * 1024];
                foreach (var entry in zip.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    if (string.IsNullOrEmpty(entry.Name) && entry.Length == 0) continue;
                    string key = NormalizePayloadPath(entry.FullName);
                    if (!manifest.Files.TryGetValue(key, out string? expectedHash) || !extracted.Add(key))
                        throw new InvalidDataException("Setup archive has an unlisted or duplicate file.");
                    if (entry.Length < 0 || entry.Length > remainingBytes)
                        throw new InvalidDataException("Setup archive exceeds the expanded size limit.");
                    remainingBytes -= entry.Length;
                    string rel = key.Replace('/', Path.DirectorySeparatorChar);
                    string target = ResolveChildPath(stageDir, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);

                    using (var input = entry.Open())
                    using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write))
                    {
                        long remaining = entry.Length;
                        int read;
                        while ((read = input.Read(buffer)) != 0)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (read > remaining) throw new InvalidDataException("Setup file exceeds its declared length.");
                            output.Write(buffer, 0, read);
                            remaining -= read;
                        }
                        if (remaining != 0) throw new InvalidDataException("Setup file ended early.");
                    }
                    if (!string.Equals(ComputeSha256Hex(target), expectedHash, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"Payload verification failed for {rel}.");

                    done++;
                    progress.Report(new($"Installing {entry.Name}", done, manifest.Files.Count + 2));
                }
                if (extracted.Count != manifest.Files.Count)
                    throw new InvalidDataException("Setup archive is missing a listed file.");
            }

            ct.ThrowIfCancellationRequested();
            string selfExe = Environment.ProcessPath ?? throw new IOException("Couldn't locate setup executable.");
            File.Copy(selfExe, Path.Combine(stageDir, "Uninstall.exe"), overwrite: true);
            done++;
            progress.Report(new("Finishing setup...", done, manifest.Files.Count + 2));

            // Swap staged dir in place; restore backup if the move fails.
            if (Directory.Exists(backupDir)) RemoveTreeSafe(backupDir);
            bool hadExisting = Directory.Exists(appFull);
            if (hadExisting) Directory.Move(appFull, backupDir);
            try
            {
                Directory.Move(stageDir, appFull);
            }
            catch
            {
                if (hadExisting && Directory.Exists(backupDir) && !Directory.Exists(appFull))
                    Directory.Move(backupDir, appFull);
                throw;
            }
            if (Directory.Exists(backupDir))
            {
                try { RemoveTreeSafe(backupDir); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    System.Diagnostics.Trace.TraceWarning($"Previous install cleanup failed: {ex.GetType().Name}.");
                }
            }

            if (createStartMenu)
            {
                string shortcutDir = Path.GetDirectoryName(paths.ShortcutPath)!;
                Directory.CreateDirectory(shortcutDir);
                ShellShortcut.Create(paths.ShortcutPath, paths.Executable, paths.AppDir);
            }
            if (createDesktop)
            {
                string desktopDir = Path.GetDirectoryName(paths.DesktopShortcutPath)!;
                Directory.CreateDirectory(desktopDir);
                ShellShortcut.Create(paths.DesktopShortcutPath, paths.Executable, paths.AppDir);
            }
            if (createStartMenu || createDesktop)
                ShellShortcut.NotifyShellChanged();
            WriteUninstallRegistration(paths, manifest.Version);

            progress.Report(new("Ready.", manifest.Files.Count + 2, manifest.Files.Count + 2));
        }
        catch
        {
            if (Directory.Exists(stageDir))
            {
                try { RemoveTreeSafe(stageDir); }
                catch (IOException) { }
            }
            throw;
        }
    }

    internal static void Uninstall(SetupPaths paths, bool removeVault, bool removeSettings,
        IProgress<InstallProgress> progress, bool scheduleSelfDelete = true)
    {
        if (IsAppRunning(paths.RunningMutex))
            throw new IOException("Close YINWYR before uninstalling.");

        progress.Report(new("Removing shortcut and registration...", 0, 3));
        bool removedShortcut = false;
        if (File.Exists(paths.ShortcutPath)) { File.Delete(paths.ShortcutPath); removedShortcut = true; }
        if (File.Exists(paths.DesktopShortcutPath)) { File.Delete(paths.DesktopShortcutPath); removedShortcut = true; }
        if (removedShortcut) ShellShortcut.NotifyShellChanged();
        if (paths == SetupPaths.Default())
        {
            using var run = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            if (run?.GetValue("YINWYR") is string command &&
                string.Equals(command, $"\"{paths.Executable}\" --tray", StringComparison.OrdinalIgnoreCase))
                run.DeleteValue("YINWYR", throwOnMissingValue: false);
        }
        RemoveUninstallRegistration(paths);

        progress.Report(new("Removing selected local data...", 1, 3));
        if (removeVault || removeSettings)
        {
            string dataRoot = Path.GetFullPath(paths.DataDir);
            EnsureNotReparsePoint(dataRoot);
            if (removeSettings)
            {
                RemoveAppData(dataRoot, keepAccount: !removeVault);
            }
            else if (removeVault)
            {
                string accountDir = Path.Combine(dataRoot, "account");
                if (Directory.Exists(accountDir) || File.Exists(accountDir))
                    RemoveAppData(accountDir, keepAccount: false);
            }
        }

        progress.Report(new("Removing app files...", 2, 3));
        string appRoot = Path.GetFullPath(paths.AppDir);
        string selfExe = Path.GetFullPath(Environment.ProcessPath ?? "");
        if (Directory.Exists(appRoot))
        {
            EnsureNotReparsePoint(appRoot);
            bool runningFromAppDir = selfExe.StartsWith(appRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            foreach (string entry in Directory.EnumerateFileSystemEntries(appRoot))
            {
                if (runningFromAppDir && string.Equals(Path.GetFullPath(entry), selfExe, StringComparison.OrdinalIgnoreCase))
                    continue;
                RemoveTreeSafe(entry);
            }
            if (!runningFromAppDir)
            {
                Directory.Delete(appRoot, recursive: false);
            }
            else if (scheduleSelfDelete)
            {
                ScheduleDeleteSelf(appRoot, selfExe);
            }
        }

        progress.Report(new("Uninstalled.", 3, 3));
    }

    private static void ScheduleDeleteSelf(string appDir, string selfExe)
    {
        // Wait briefly for this process to exit before removing Uninstall.exe.
        string args = $"/c ping 127.0.0.1 -n 3 > nul & del /f /q \"{selfExe}\" & rmdir \"{appDir}\"";
        Process.Start(new ProcessStartInfo("cmd.exe", args)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden
        });
    }

    private static void WriteUninstallRegistration(SetupPaths paths, string version)
    {
        using var key = Registry.CurrentUser.CreateSubKey(paths.UninstallKey, writable: true)
            ?? throw new IOException("Couldn't register YINWYR in Windows Settings.");
        key.SetValue("DisplayName", "YINWYR");
        key.SetValue("DisplayVersion", version);
        key.SetValue("Publisher", "DarkOrbitWeaver");
        key.SetValue("InstallLocation", paths.AppDir);
        key.SetValue("DisplayIcon", paths.Executable);
        key.SetValue("UninstallString", $"\"{paths.Uninstaller}\" --uninstall");
        key.SetValue("QuietUninstallString", $"\"{paths.Uninstaller}\" --uninstall --silent");
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    private static void CheckInstalledVersion(SetupPaths paths, string incoming)
    {
        if (!File.Exists(paths.Executable)) return;
        using var key = Registry.CurrentUser.OpenSubKey(paths.UninstallKey);
        if (key?.GetValue("InstallLocation") is not string location ||
            !string.Equals(Path.GetFullPath(location), Path.GetFullPath(paths.AppDir), StringComparison.OrdinalIgnoreCase) ||
            key.GetValue("DisplayVersion") is not string installed)
            throw new IOException("Couldn't verify the installed version. Check your installation before updating.");
        if (CompareVersions(installed, incoming) > 0)
            throw new IOException("A newer version of YINWYR is already installed.");
    }

    internal static int CompareVersions(string installed, string incoming)
    {
        static (Version Core, string[] Labels) Parse(string text)
        {
            string[] parts = text.Split('-', 2);
            string[] labels = parts.Length == 1 ? [] : parts[1].Split('.');
            if (!Version.TryParse(parts[0], out var core) || core.Build < 0 || core.Revision >= 0 ||
                core.ToString() != parts[0] || labels.Any(label => label.Length == 0 ||
                    label.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')))
                throw new InvalidDataException("Couldn't compare YINWYR versions.");
            return (core, labels);
        }

        var left = Parse(installed);
        var right = Parse(incoming);
        int order = left.Core.CompareTo(right.Core);
        if (order != 0) return order;
        // Stable releases follow prereleases of the same version.
        if (left.Labels.Length == 0 || right.Labels.Length == 0)
            return right.Labels.Length.CompareTo(left.Labels.Length);
        for (int i = 0; i < Math.Min(left.Labels.Length, right.Labels.Length); i++)
        {
            string a = left.Labels[i], b = right.Labels[i];
            if (a == b) continue;
            bool numeric = a.All(char.IsAsciiDigit);
            if (numeric != b.All(char.IsAsciiDigit)) return numeric ? -1 : 1;
            if (numeric && a.Length != b.Length) return a.Length.CompareTo(b.Length);
            return string.CompareOrdinal(a, b);
        }
        return left.Labels.Length.CompareTo(right.Labels.Length);
    }

    private static void RemoveUninstallRegistration(SetupPaths paths)
    {
        using var existing = Registry.CurrentUser.OpenSubKey(paths.UninstallKey, writable: false);
        if (existing is null) return;
        string? location = existing.GetValue("InstallLocation") as string;
        if (!string.IsNullOrEmpty(location) &&
            !string.Equals(Path.GetFullPath(location), Path.GetFullPath(paths.AppDir), StringComparison.OrdinalIgnoreCase))
            return;
        Registry.CurrentUser.DeleteSubKeyTree(paths.UninstallKey, throwOnMissingSubKey: false);
    }

    private static string NormalizePayloadPath(string path)
    {
        string normalized = path.Replace('\\', '/');
        foreach (string part in normalized.Split('/'))
        {
            if (part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || IsReservedFileName(part))
                throw new InvalidDataException("Setup archive contains an invalid path.");
        }
        return normalized;
    }

    private static bool IsReservedFileName(string part)
    {
        string name = part.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        return name is "CON" or "PRN" or "AUX" or "NUL" ||
            name.Length == 4 && (name.StartsWith("COM", StringComparison.Ordinal) || name.StartsWith("LPT", StringComparison.Ordinal)) &&
            "123456789¹²³".Contains(name[3]);
    }

    private static string ResolveChildPath(string root, string relative)
    {
        string fullRoot = Path.GetFullPath(root);
        string candidate = Path.GetFullPath(Path.Combine(fullRoot, relative));
        if (!candidate.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Payload entry escaped install folder: {relative}");
        return candidate;
    }

    private static void EnsureNotReparsePoint(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return;
        var attr = File.GetAttributes(path);
        if ((attr & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"Refusing to modify link or junction: {path}");
    }

    private static void RemoveAppData(string path, bool keepAccount)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return;
        EnsureNotReparsePoint(path);
        var attr = File.GetAttributes(path);
        if ((attr & FileAttributes.Directory) == 0)
        {
            File.SetAttributes(path, FileAttributes.Normal);
            File.Delete(path);
            return;
        }
        foreach (string child in Directory.EnumerateFileSystemEntries(path))
        {
            string name = Path.GetFileName(child);
            if (keepAccount && string.Equals(name, "account", StringComparison.OrdinalIgnoreCase)) continue;
            RemoveAppData(child, keepAccount: false);
        }
        if (!keepAccount) Directory.Delete(path, recursive: false);
    }

    private static void RemoveTreeSafe(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return;
        EnsureNotReparsePoint(path);
        var attr = File.GetAttributes(path);
        if ((attr & FileAttributes.Directory) == 0)
        {
            File.SetAttributes(path, FileAttributes.Normal);
            File.Delete(path);
            return;
        }
        foreach (string child in Directory.EnumerateFileSystemEntries(path))
            RemoveTreeSafe(child);
        Directory.Delete(path, recursive: false);
    }

    private static string ComputeSha256Hex(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}

// Direct COM IShellLinkW/IPersistFile so we don't shell out to WScript.Shell.
[SupportedOSPlatform("windows")]
internal static unsafe class ShellShortcut
{
    private static readonly Guid ShellLinkClass = new("00021401-0000-0000-C000-000000000046");
    private static readonly Guid ShellLinkInterface = new("000214F9-0000-0000-C000-000000000046");
    private static readonly Guid PersistFileInterface = new("0000010B-0000-0000-C000-000000000046");
    private const int RpcChangedMode = unchecked((int)0x80010106);

    internal static void Create(string file, string target, string workingDirectory)
    {
        int hrInit = CoInitializeEx(0, 0);
        if (hrInit != RpcChangedMode && hrInit < 0)
            throw new IOException($"Could not initialize COM (0x{hrInit:X8}).");

        nint link = 0, persist = 0;
        try
        {
            Check(CoCreateInstance(in ShellLinkClass, 0, 1, in ShellLinkInterface, out link), "create shortcut");
            Guid iid = PersistFileInterface;
            Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(link, 0))(link, &iid, &persist), "open shortcut persistence");
            fixed (char* pTarget = target, pWork = workingDirectory, pFile = file)
            {
                Check(((delegate* unmanaged[Stdcall]<nint, char*, int>)Slot(link, 20))(link, pTarget), "set shortcut target");
                Check(((delegate* unmanaged[Stdcall]<nint, char*, int>)Slot(link, 9))(link, pWork), "set shortcut folder");
                Check(((delegate* unmanaged[Stdcall]<nint, char*, int, int>)Slot(link, 17))(link, pTarget, 0), "set shortcut icon");
                Check(((delegate* unmanaged[Stdcall]<nint, char*, int, int>)Slot(persist, 6))(persist, pFile, 1), "save shortcut");
            }
        }
        finally
        {
            if (persist != 0) _ = ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(persist, 2))(persist);
            if (link != 0) _ = ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(link, 2))(link);
            if (hrInit >= 0) CoUninitialize();
        }
    }

    internal static void NotifyShellChanged() => SHChangeNotify(0x08000000, 0, 0, 0);

    private static nint Slot(nint instance, int index) => (*(nint**)instance)[index];
    private static void Check(int hr, string op)
    {
        if (hr < 0) throw new IOException($"Setup could not {op} (0x{hr:X8}).");
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern void SHChangeNotify(int eventId, uint flags, nint item1, nint item2);
    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(nint reserved, uint flags);
    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();
    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint instance);
}
