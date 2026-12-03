using Microsoft.VisualStudio.TestTools.UnitTesting;
using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace RBX_Alt_Manager.Tests
{
    /// <summary>
    /// Installing the WinDivert driver files: only the pinned official release is accepted, only the x86 files are
    /// written, and a missing or changed file is reported with the folder it belongs in.
    /// </summary>
    [TestClass]
    public class WinDivertFilesTests
    {
        private string Folder;

        [TestInitialize]
        public void Setup() => Folder = Path.Combine(Path.GetTempPath(), "cram-windivert-test-" + Guid.NewGuid().ToString("N"));

        [TestCleanup]
        public void Cleanup() { try { Directory.Delete(Folder, true); } catch (Exception) { } }

        private static string Sha(byte[] B) { using (var H = SHA256.Create()) return string.Concat(H.ComputeHash(B).Select(X => X.ToString("x2"))); }

        private static readonly Dictionary<string, byte[]> Contents = new Dictionary<string, byte[]>
        {
            ["WinDivert-2.2.2-A/x86/WinDivert.dll"] = Encoding.ASCII.GetBytes("dll32"),
            ["WinDivert-2.2.2-A/x86/WinDivert64.sys"] = Encoding.ASCII.GetBytes("sys64"),
            ["WinDivert-2.2.2-A/x86/WinDivert32.sys"] = Encoding.ASCII.GetBytes("sys32"),
            ["WinDivert-2.2.2-A/LICENSE"] = Encoding.ASCII.GetBytes("license"),
            ["WinDivert-2.2.2-A/x64/WinDivert.dll"] = Encoding.ASCII.GetBytes("dll64"),
        };

        private static byte[] Zip(Dictionary<string, byte[]> Files)
        {
            using (var M = new MemoryStream())
            {
                using (var Z = new ZipArchive(M, ZipArchiveMode.Create, true))
                    foreach (var F in Files)
                        using (var S = Z.CreateEntry(F.Key).Open()) S.Write(F.Value, 0, F.Value.Length);

                return M.ToArray();
            }
        }

        private static Dictionary<string, string> Pins() => new Dictionary<string, string>
        {
            ["WinDivert.dll"] = Sha(Contents["WinDivert-2.2.2-A/x86/WinDivert.dll"]),
            ["WinDivert64.sys"] = Sha(Contents["WinDivert-2.2.2-A/x86/WinDivert64.sys"]),
            ["WinDivert32.sys"] = Sha(Contents["WinDivert-2.2.2-A/x86/WinDivert32.sys"]),
            ["LICENSE"] = Sha(Contents["WinDivert-2.2.2-A/LICENSE"]),
        };

        [TestMethod]
        public void TheRealReleaseIsPinned()
        {
            Assert.AreEqual("63cb41763bb4b20f600b6de04e991a9c2be73279e317d4d82f237b150c5f3f15", WinDivertFiles.ReleaseSha256);
            Assert.AreEqual("a321649090c21aaa7529ce5d019d242b1d5f2a2aff04bc3224db409641604a83", WinDivertFiles.FileSha256["WinDivert.dll"]);
            Assert.AreEqual("8da085332782708d8767bcace5327a6ec7283c17cfb85e40b03cd2323a90ddc2", WinDivertFiles.FileSha256["WinDivert64.sys"]);
            StringAssert.StartsWith(WinDivertFiles.ReleaseUrl, "https://github.com/basil00/WinDivert/releases/download/v2.2.2/");
        }

        [TestMethod]
        public void Install_WritesOnlyTheX86Files()
        {
            byte[] Release = Zip(Contents);

            WinDivertFiles.Install(Release, Folder, Sha(Release), Pins());

            CollectionAssert.AreEquivalent(new[] { "LICENSE", "WinDivert.dll", "WinDivert32.sys", "WinDivert64.sys" },
                Directory.GetFiles(Folder).Select(Path.GetFileName).ToArray());
            Assert.AreEqual("dll32", File.ReadAllText(Path.Combine(Folder, "WinDivert.dll")));
            Assert.IsNull(WinDivertFiles.Problem(Folder, Pins()));
        }

        [TestMethod]
        public void Install_RefusesADifferentDownload_AndWritesNothing()
        {
            byte[] Release = Zip(Contents);

            Assert.ThrowsException<InvalidDataException>(() => WinDivertFiles.Install(Release, Folder, new string('0', 64), Pins()));
            Assert.IsFalse(Directory.Exists(Folder) && Directory.GetFiles(Folder).Any());
        }

        [TestMethod]
        public void Install_RefusesAReleaseWhoseFilesDoNotMatch()
        {
            var Tampered = new Dictionary<string, byte[]>(Contents) { ["WinDivert-2.2.2-A/x86/WinDivert.dll"] = Encoding.ASCII.GetBytes("evil") };
            byte[] Release = Zip(Tampered);

            Assert.ThrowsException<InvalidDataException>(() => WinDivertFiles.Install(Release, Folder, Sha(Release), Pins()));
            Assert.IsFalse(Directory.Exists(Folder) && Directory.GetFiles(Folder).Any());
        }

        [TestMethod]
        public void Problem_NamesTheFolder_WhenFilesAreMissing()
        {
            string P = WinDivertFiles.Problem(Folder, Pins());

            StringAssert.Contains(P, Folder);
            StringAssert.Contains(P, "WinDivert");
        }

        [TestMethod]
        public void Problem_ReportsAChangedFile()
        {
            byte[] Release = Zip(Contents);
            WinDivertFiles.Install(Release, Folder, Sha(Release), Pins());

            File.WriteAllText(Path.Combine(Folder, "WinDivert64.sys"), "changed");

            StringAssert.Contains(WinDivertFiles.Problem(Folder, Pins()), "WinDivert64.sys");
        }
    }
}
