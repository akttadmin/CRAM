using Microsoft.VisualStudio.TestTools.UnitTesting;
using RBX_Alt_Manager.Classes;

namespace RBX_Alt_Manager.Tests
{
    [TestClass]
    public class SecretSettingTests
    {
        private const string Proxy = "socks5://user:hunter2@1.2.3.4:1080";

        [TestMethod]
        public void Protect_ThenUnprotect_RoundTrips()
        {
            Assert.AreEqual(Proxy, SecretSetting.Unprotect(SecretSetting.Protect(Proxy)));
        }

        [TestMethod]
        public void ProtectedValue_DoesNotContainThePlaintext()
        {
            string Stored = SecretSetting.Protect(Proxy);

            Assert.IsFalse(Stored.Contains("hunter2"));
            Assert.IsFalse(Stored.Contains("1.2.3.4"));
            Assert.IsTrue(SecretSetting.IsProtected(Stored));
        }

        [TestMethod]
        public void LegacyPlaintextValue_IsReadAsIs_AndReportedUnprotected()
        {
            Assert.AreEqual(Proxy, SecretSetting.Unprotect(Proxy));
            Assert.IsFalse(SecretSetting.IsProtected(Proxy));
        }

        [DataTestMethod]
        [DataRow(null)]
        [DataRow("")]
        public void Empty_StaysEmpty(string Value)
        {
            Assert.IsTrue(string.IsNullOrEmpty(SecretSetting.Protect(Value)));
            Assert.IsTrue(string.IsNullOrEmpty(SecretSetting.Unprotect(Value)));
        }

        [TestMethod]
        public void Undecryptable_IsNotTreatedAsNoProxy()
        {
            string Result = SecretSetting.Unprotect("dpapi:bm90IHJlYWxseSBlbmNyeXB0ZWQ=");

            Assert.IsFalse(string.IsNullOrWhiteSpace(Result), "an unreadable proxy must not silently become 'direct'");
            Assert.IsFalse(ProxyEntry.TryParse(Result, out _), "it must parse as invalid, so routes fail closed");
        }
    }
}
