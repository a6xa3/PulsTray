using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Puls
{
    internal interface ICredentialStore
    {
        string Read(string reference);
        bool Write(string reference, string value);
        bool Delete(string reference);
    }

    // Generic credentials for the current Windows user, on this machine only.
    // A reference contains no part or digest of the key itself.
    internal sealed class CredentialStore : ICredentialStore
    {
        internal static readonly ICredentialStore Windows = new CredentialStore();
        internal const int MaximumLength = 5 * 512;
        private const uint Generic = 1, LocalMachine = 2;
        private const int NotFound = 1168;
        private const string Prefix = "PulsTray:API:";

        private static string Scope(AiProfile profile)
        {
            using (var hash = SHA256.Create())
            {
                var name = Encoding.UTF8.GetBytes(profile.Provider + "\n" + profile.BaseUrl);
                return BitConverter.ToString(hash.ComputeHash(name)).Replace("-", "");
            }
        }

        internal static string NewReference(AiProfile profile)
        {
            return Scope(profile) + ":" + Guid.NewGuid().ToString("N");
        }

        internal static bool Matches(AiProfile profile)
        {
            string reference = profile.KeyReference;
            Guid id;
            return reference != null && reference.Length == 97 &&
                reference.StartsWith(Scope(profile) + ":", StringComparison.Ordinal) &&
                Guid.TryParseExact(reference.Substring(65), "N", out id);
        }

        // Only a validated, locally derived PulsTray target reaches these APIs.
        [StructLayout(LayoutKind.Sequential)]
        private struct Credential
        {
            public uint Flags, Type;
            public IntPtr TargetName, Comment;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
            public int BlobSize;
            public IntPtr Blob;
            public uint Persist, AttributeCount;
            public IntPtr Attributes, TargetAlias, UserName;
        }

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern bool CredReadW(string name, uint type, uint flags, out IntPtr data);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("advapi32.dll", ExactSpelling = true)]
        private static extern bool CredWriteW(ref Credential data, uint flags);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CredDeleteW(string name, uint type, uint flags);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("advapi32.dll", ExactSpelling = true)]
        private static extern void CredFree(IntPtr buffer);

        public string Read(string reference)
        {
            IntPtr buffer;
            if (!CredReadW(Prefix + reference, Generic, 0, out buffer)) return null;
            try
            {
                var item = (Credential)Marshal.PtrToStructure(buffer, typeof(Credential));
                if (item.Blob == IntPtr.Zero || item.BlobSize < 1 || item.BlobSize > MaximumLength) return null;
                try
                {
                    if (item.Type != Generic || item.Persist != LocalMachine) return null;
                    for (int i = 0; i < item.BlobSize; ++i)
                    {
                        byte b = Marshal.ReadByte(item.Blob, i);
                        if (b < 33 || b > 126) return null;
                    }
                    return Marshal.PtrToStringAnsi(item.Blob, item.BlobSize);
                }
                finally
                {
                    for (int i = 0; i < item.BlobSize; ++i) Marshal.WriteByte(item.Blob, i, 0);
                }
            }
            finally { CredFree(buffer); }
        }

        public bool Write(string reference, string value)
        {
            // ValidKey permits printable ASCII only. Byte length therefore equals character count.
            if (!AiProfile.ValidKey(value) || value.Length > MaximumLength) return false;
            var item = new Credential { Type = Generic, Persist = LocalMachine, BlobSize = value.Length };
            try
            {
                item.TargetName = Marshal.StringToCoTaskMemUni(Prefix + reference);
                item.UserName = Marshal.StringToCoTaskMemUni("PulsTray");
                item.Blob = Marshal.StringToCoTaskMemAnsi(value);
                return CredWriteW(ref item, 0);
            }
            finally
            {
                if (item.Blob != IntPtr.Zero) Marshal.ZeroFreeCoTaskMemAnsi(item.Blob);
                Marshal.FreeCoTaskMem(item.TargetName);
                Marshal.FreeCoTaskMem(item.UserName);
            }
        }

        public bool Delete(string reference)
        {
            return CredDeleteW(Prefix + reference, Generic, 0) || Marshal.GetLastWin32Error() == NotFound;
        }
    }
}
