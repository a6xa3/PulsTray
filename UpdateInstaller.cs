using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Puls
{
    // This installer only replaces its own portable executable. No caller-supplied paths.
    internal sealed class UpdateInstaller : IDisposable
    {
        private readonly string target = Preferences.Executable;
        private string Previous { get { return target + ".previous"; } }
        private readonly List<SafeFileHandle> folders = new List<SafeFileHandle>();
        private string staged, backup, archive;
        private Stamp original, incoming, prior;
        private FileStream currentLock, newLock;
        private bool disposed, applied, attempted;

        private UpdateInstaller() { }

        [StructLayout(LayoutKind.Sequential)]
        private struct Info
        {
            public FileAttributes Attributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
            public uint Volume, HighSize, LowSize, Links, HighId, LowId;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share,
            IntPtr security, uint mode, uint flags, IntPtr template);
        [DllImport("kernel32.dll")]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out Info info);
        [DllImport("kernel32.dll")]
        private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int type, ref int flag, int size);
        private const uint OpenReparsePoint = 0x00200000, BackupSemantics = 0x02000000;

        private static Info Inspect(SafeFileHandle h, bool folder)
        {
            Info info;
            if (h.IsInvalid || !GetFileInformationByHandle(h, out info) ||
                (info.Attributes & FileAttributes.ReparsePoint) != 0 ||
                ((info.Attributes & FileAttributes.Directory) != 0) != folder ||
                (!folder && info.Links != 1))
                throw new IOException("Для обновления нужна локальная папка без ссылок.");
            return info;
        }

        private sealed class Stamp
        {
            private readonly Info id;
            internal string Hash;
            internal Stamp(FileStream stream) { id = Inspect(stream.SafeFileHandle, false); }
            internal bool Matches(SafeFileHandle handle)
            {
                var now = Inspect(handle, false);
                return now.Volume == id.Volume && now.HighId == id.HighId && now.LowId == id.LowId;
            }
        }

        private static string Digest(FileStream stream)
        {
            stream.Position = 0;
            using (var hash = SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }

        private static FileStream Open(string path, Stamp expected = null, bool moving = false)
        {
            var handle = CreateFile(path, 0x80000000, moving ? FileShare.Read | FileShare.Delete : FileShare.Read,
                IntPtr.Zero, 3, OpenReparsePoint, IntPtr.Zero);
            try
            {
                Inspect(handle, false);
                var stream = new FileStream(handle, FileAccess.Read);
                if (expected != null && (!expected.Matches(handle) || Digest(stream) != expected.Hash))
                    throw new IOException("Файл изменился во время обновления.");
                return stream;
            }
            catch { handle.Dispose(); throw; }
        }

        private static string RandomSuffix()
        {
            byte[] bytes = new byte[16];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            return BitConverter.ToString(bytes).Replace("-", "");
        }

        private static bool Controlled(string dir)
        {
            var acl = Directory.GetAccessControl(dir);
            using (var user = WindowsIdentity.GetCurrent())
                if (!acl.GetOwner(typeof(SecurityIdentifier)).Equals(user.User)) return false;
            const FileSystemRights modify = FileSystemRights.Write | FileSystemRights.Delete |
                FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions |
                FileSystemRights.TakeOwnership;
            foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (rule.AccessControlType != AccessControlType.Allow || (rule.FileSystemRights & modify) == 0) continue;
                var sid = (SecurityIdentifier)rule.IdentityReference;
                if (sid.IsWellKnown(WellKnownSidType.WorldSid) || sid.IsWellKnown(WellKnownSidType.BuiltinUsersSid) ||
                    sid.IsWellKnown(WellKnownSidType.AuthenticatedUserSid) || sid.IsWellKnown(WellKnownSidType.BuiltinGuestsSid))
                    return false;
            }
            return true;
        }

        internal static bool LocalPath(string path)
        {
            if (string.IsNullOrEmpty(path) || path.Length < 4 || path.Length > 210 ||
                path[1] != ':' || path[2] != '\\' || path.IndexOf(':', 2) >= 0 ||
                !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return false;
            try { return Path.GetFullPath(path).Equals(path, StringComparison.OrdinalIgnoreCase); }
            catch (Exception) { return false; }
        }

        private void CheckLocation()
        {
            if (Preferences.Elevated || !LocalPath(target))
                throw new IOException("Запустите программу без повышения прав из личной папки.");
            using (var process = Process.GetCurrentProcess())
                if (!target.Equals(process.MainModule.FileName, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Путь к программе изменился.");
            var drive = new DriveInfo(Path.GetPathRoot(target));
            if (drive.DriveType != DriveType.Fixed || drive.DriveFormat != "NTFS") throw new IOException();
            var dir = Path.GetDirectoryName(target);
            var chain = new Stack<string>();
            for (var item = new DirectoryInfo(dir); item != null; item = item.Parent) chain.Push(item.FullName);
            foreach (string part in chain)
            {
                var handle = CreateFile(part, 0x80, FileShare.ReadWrite, IntPtr.Zero, 3,
                    OpenReparsePoint | BackupSemantics, IntPtr.Zero);
                folders.Add(handle);
                Inspect(handle, true);
            }
            if (!Controlled(dir)) throw new IOException("Выберите личную папку для установки.");
            currentLock = Open(target);
        }

        internal static bool Allowed()
        {
            try { using (var check = new UpdateInstaller()) check.CheckLocation(); return true; }
            catch (Exception) { return false; }
        }

        internal static UpdateInstaller Stage(ReleaseInfo release, byte[] image)
        {
            if (release == null || image == null) throw new InvalidDataException();
            Version version = release.Version;
            string hash = release.Digest, tag = release.Tag;
            if (version == null || version.Build < 0 || version.Revision != -1 ||
                !UpdateFeed.ValidImage(release, image) || hash != release.Digest ||
                tag != release.Tag || version != release.Version)
                throw new InvalidDataException("Проверка обновления не пройдена.");
            var installer = new UpdateInstaller();
            try
            {
                installer.CheckLocation();
                installer.Prepare(image, hash, version);
                return installer;
            }
            catch { installer.Dispose(); throw; }
        }

        private void Prepare(byte[] image, string hash, Version version)
        {
            original = new Stamp(currentLock) { Hash = Digest(currentLock) };
            var present = FileVersionInfo.GetVersionInfo(target);
            if (version <= new Version(present.FileMajorPart, present.FileMinorPart, present.FileBuildPart))
                throw new InvalidDataException("Версия не новее установленной.");
            if (Directory.Exists(Previous)) throw new IOException("Путь резервной копии занят.");
            if (File.Exists(Previous))
            {
                using (var old = Open(Previous))
                {
                    if (string.IsNullOrEmpty(present.ProductName) ||
                        FileVersionInfo.GetVersionInfo(Previous).ProductName != present.ProductName)
                        throw new IOException("Файл .previous занят. Переместите его перед обновлением.");
                    prior = new Stamp(old) { Hash = Digest(old) };
                }
            }
            staged = target + "." + RandomSuffix() + ".tmp";
            using (var output = new FileStream(staged, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                incoming = new Stamp(output) { Hash = hash };
                output.Write(image, 0, image.Length);
                output.Flush(true);
            }
            newLock = Open(staged, incoming);
            var info = FileVersionInfo.GetVersionInfo(staged);
            if (!VersionMatches(version, new Version(info.FileMajorPart, info.FileMinorPart,
                info.FileBuildPart, info.FilePrivatePart)) || info.ProductName != present.ProductName)
                throw new InvalidDataException("Версия программы не совпадает с выпуском.");
        }

        internal static bool VersionMatches(Version declared, Version actual)
        {
            return declared != null && actual != null && declared.Build >= 0 && declared.Revision == -1 &&
                actual.Revision == 0 && declared.Major == actual.Major && declared.Minor == actual.Minor &&
                declared.Build == actual.Build;
        }

        private static void Move(string from, string to, Stamp expected)
        {
            // Both names are in the same pinned directory. File.Move refuses an occupied destination.
            using (Open(from, expected, true)) File.Move(from, to);
        }

        private void Unlock()
        {
            if (currentLock != null) currentLock.Dispose();
            if (newLock != null) newLock.Dispose();
            currentLock = newLock = null;
        }

        internal void Apply()
        {
            if (disposed || attempted || newLock == null) throw new InvalidOperationException();
            attempted = true;
            if (!original.Matches(currentLock.SafeFileHandle) || !incoming.Matches(newLock.SafeFileHandle))
                throw new IOException("Файл изменился во время обновления.");
            backup = target + "." + RandomSuffix() + ".bak";
            if (prior != null)
            {
                string older = Previous + "." + RandomSuffix() + ".bak";
                Move(Previous, older, prior);
                archive = older;
            }
            Unlock();
            try
            {
                // Never pass a predictable, possibly occupied backup name to ReplaceFile.
                try { File.Replace(staged, target, backup); }
                catch (IOException e)
                {
                    if ((e.HResult & 65535) != 32 || !File.Exists(target) || File.Exists(backup)) throw;
                    Move(target, backup, original);
                    Move(staged, target, incoming);
                }
                applied = true;
                newLock = Open(target, incoming); // Keep the verified image read-only through Process.Start.
                Move(backup, Previous, original);
                backup = Previous;
                currentLock = Open(backup, original);
            }
            catch
            {
                if (applied) Rollback();
                else
                {
                    if (!File.Exists(target) && File.Exists(backup)) Move(backup, target, original);
                    RestorePrior();
                }
                throw;
            }
        }

        private void RestorePrior()
        {
            if (archive != null) Move(archive, Previous, prior);
            archive = null;
        }

        internal void Rollback()
        {
            if (disposed) throw new ObjectDisposedException("UpdateInstaller");
            if (!applied) return;
            Unlock();
            // ReplaceFile wants an exclusive replacement handle, unavailable for the running old image.
            using (Open(backup, original, true))
            {
                Move(target, staged, incoming);
                try { File.Move(backup, target); }
                catch { Move(staged, target, incoming); throw; }
            }
            applied = false;
            using (Open(target, original)) { }
            RestorePrior();
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            Unlock();
            if (!applied && staged != null && incoming != null)
            {
                // Delete by handle only if this is still the exact temporary file we created.
                try
                {
                    using (var file = CreateFile(staged, 0x10080, FileShare.None, IntPtr.Zero, 3,
                        OpenReparsePoint, IntPtr.Zero))
                    {
                        int remove = 1;
                        if (!file.IsInvalid && incoming.Matches(file)) SetFileInformationByHandle(file, 4, ref remove, 4);
                    }
                }
                catch (IOException) { }
            }
            foreach (var handle in folders) handle.Dispose();
            folders.Clear();
        }
    }
}
