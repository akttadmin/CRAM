using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// The WinDivert 2.2.2 driver files (LGPL-3.0 / GPL-2.0, https://reqrypt.org/windivert.html), kept in a
    /// "WinDivert" folder next to the app. They are not shipped with the app: they are downloaded from the official
    /// GitHub release on request, and only the pinned release with the pinned files is accepted.
    /// Antivirus programs, Windows Defender included, often flag WinDivert as a "potentially unwanted" tool because it
    /// can intercept network traffic, so the folder may need an exclusion.
    /// </summary>
    internal static class WinDivertFiles
    {
        public const string ReleaseUrl = "https://github.com/basil00/WinDivert/releases/download/v2.2.2/WinDivert-2.2.2-A.zip";
        public const string ReleaseSha256 = "63cb41763bb4b20f600b6de04e991a9c2be73279e317d4d82f237b150c5f3f15";

        /// <summary>The x86 build (this app is 32-bit); WinDivert64.sys is the driver on 64-bit Windows.</summary>
        public static readonly IReadOnlyDictionary<string, string> FileSha256 = new Dictionary<string, string>
        {
            ["WinDivert.dll"] = "a321649090c21aaa7529ce5d019d242b1d5f2a2aff04bc3224db409641604a83",
            ["WinDivert64.sys"] = "8da085332782708d8767bcace5327a6ec7283c17cfb85e40b03cd2323a90ddc2",
            ["WinDivert32.sys"] = "2f43f4251be4d72dd56c91bf6cce475d379eb9ba6c4dda2be3022ea633d5e807",
            ["LICENSE"] = "14a0cb5214d536e4fdae6aa3f5696f981eeda106cd026e9794bba489ee79d628",
        };

        /// <summary>Where the files are looked for; tests may point elsewhere.</summary>
        internal static string FolderOverride;

        public static string Folder => FolderOverride ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "WinDivert");

        public static string Problem() => Problem(Folder, FileSha256);

        /// <summary>Null when every file is present and unchanged; otherwise what is wrong, naming the folder.</summary>
        internal static string Problem(string Folder, IReadOnlyDictionary<string, string> Pins)
        {
            foreach (var Pin in Pins)
            {
                string Path = System.IO.Path.Combine(Folder, Pin.Key);

                if (!File.Exists(Path))
                    return $"The WinDivert driver is not installed (missing {Pin.Key} in {Folder}). Use Proxy > Install WinDivert driver. If your antivirus removes it, add an exclusion for that folder.";

                string Actual;

                try { Actual = Sha256(File.ReadAllBytes(Path)); }
                catch (Exception Ex) when (Ex is IOException || Ex is UnauthorizedAccessException)
                {
                    return $"{Pin.Key} in {Folder} cannot be read ({Ex.Message}). If your antivirus blocks it, add an exclusion for that folder.";
                }

                if (!string.Equals(Actual, Pin.Value, StringComparison.OrdinalIgnoreCase))
                    return $"{Pin.Key} in {Folder} has been changed and will not be used. Reinstall the WinDivert driver.";
            }

            return null;
        }

        public static async Task InstallAsync()
        {
            byte[] Release;

            using (var Client = new HttpClient { Timeout = TimeSpan.FromMinutes(2) })
                Release = await Client.GetByteArrayAsync(ReleaseUrl).ConfigureAwait(false);

            Install(Release, Folder, ReleaseSha256, FileSha256);
        }

        /// <summary>Checks the whole release and every file before writing anything; then writes the x86 files.</summary>
        internal static void Install(byte[] Release, string Folder, string ExpectedSha256, IReadOnlyDictionary<string, string> Pins)
        {
            if (!string.Equals(Sha256(Release), ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The downloaded WinDivert release is not the expected file; nothing was installed.");

            var Files = new Dictionary<string, byte[]>();

            using (var Zip = new ZipArchive(new MemoryStream(Release), ZipArchiveMode.Read))
            {
                foreach (string Name in Pins.Keys)
                {
                    ZipArchiveEntry Entry = Zip.Entries.FirstOrDefault(E => E.FullName.EndsWith(Name == "LICENSE" ? "/LICENSE" : "/x86/" + Name, StringComparison.Ordinal) && E.FullName.Count(C => C == '/') == (Name == "LICENSE" ? 1 : 2));

                    if (Entry == null) throw new InvalidDataException($"The WinDivert release has no {Name}; nothing was installed.");

                    using (var S = Entry.Open())
                    using (var M = new MemoryStream())
                    {
                        S.CopyTo(M);
                        Files[Name] = M.ToArray();
                    }

                    if (!string.Equals(Sha256(Files[Name]), Pins[Name], StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"{Name} in the WinDivert release is not the expected file; nothing was installed.");
                }
            }

            Directory.CreateDirectory(Folder);

            foreach (var F in Files) File.WriteAllBytes(Path.Combine(Folder, F.Key), F.Value);
        }

        private static string Sha256(byte[] Data)
        {
            using (var H = SHA256.Create()) return string.Concat(H.ComputeHash(Data).Select(B => B.ToString("x2")));
        }
    }
}
