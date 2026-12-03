using Microsoft.VisualStudio.TestTools.UnitTesting;
using RBX_Alt_Manager.Classes;

namespace RBX_Alt_Manager.Tests
{
    [TestClass]
    public class ProxyEntryTests
    {
        private static ProxyEntry Parse(string Line)
        {
            Assert.IsTrue(ProxyEntry.TryParse(Line, out ProxyEntry Entry), $"expected '{Line}' to parse");
            return Entry;
        }

        [DataTestMethod]
        [DataRow("1.2.3.4:8080", "Http")]
        [DataRow("http://1.2.3.4:8080", "Http")]
        [DataRow("https://1.2.3.4:8080", "Http")]
        [DataRow("socks4://1.2.3.4:8080", "Socks4")]
        [DataRow("socks4a://1.2.3.4:8080", "Socks4")]
        [DataRow("socks5://1.2.3.4:8080", "Socks5")]
        [DataRow("SOCKS5H://1.2.3.4:8080", "Socks5")]
        public void Scheme_IsRecognised(string Line, string Expected)
        {
            var Entry = Parse(Line);

            Assert.AreEqual(Expected, Entry.Scheme.ToString());
            Assert.AreEqual("1.2.3.4", Entry.Host);
            Assert.AreEqual(8080, Entry.Port);
            Assert.IsFalse(Entry.HasCredentials);
        }

        [DataTestMethod]
        [DataRow("socks5://1.2.3.4:1080@user:pass")]   // original proxies.txt format
        [DataRow("socks5://user:pass@1.2.3.4:1080")]   // standard URI format
        public void Credentials_ParseInBothLayouts(string Line)
        {
            var Entry = Parse(Line);

            Assert.AreEqual("1.2.3.4", Entry.Host);
            Assert.AreEqual(1080, Entry.Port);
            Assert.AreEqual("user", Entry.Username);
            Assert.AreEqual("pass", Entry.Password);
        }

        [TestMethod]
        public void NumericPassword_InStandardLayout_IsNotMistakenForAPort()
        {
            var Entry = Parse("socks5://user:1234@1.2.3.4:1080");

            Assert.AreEqual("1.2.3.4", Entry.Host);
            Assert.AreEqual("1234", Entry.Password);
        }

        [TestMethod]
        public void PasswordContainingColons_IsKeptWhole()
        {
            Assert.AreEqual("p:with:colons", Parse("socks5://proxy.example.com:1080@u:p:with:colons").Password);
        }

        [DataTestMethod]
        [DataRow("socks5://[2001:db8::1]:1080", "2001:db8::1")]
        [DataRow("socks5://u:p@[::1]:1080", "::1")]
        public void Ipv6_RequiresBrackets(string Line, string ExpectedHost)
        {
            Assert.AreEqual(ExpectedHost, Parse(Line).Host);
        }

        [DataTestMethod]
        [DataRow(null)]
        [DataRow("")]
        [DataRow("   ")]
        [DataRow("# a comment")]
        [DataRow("ftp://1.2.3.4:21")]
        [DataRow("1.2.3.4")]
        [DataRow("1.2.3.4:0")]
        [DataRow("1.2.3.4:99999")]
        [DataRow("socks5://2001:db8::1:1080")]
        [DataRow("socks5://[nothex]:1080")]
        public void Invalid_IsRejected(string Line)
        {
            Assert.IsFalse(ProxyEntry.TryParse(Line, out _));
        }

        [DataTestMethod]
        [DataRow("socks5://1.2.3.4:1080@someuser:hunter2")]
        [DataRow("socks5://someuser:hunter2@1.2.3.4:1080")]
        [DataRow("1.2.3.4:1080:someuser:hunter2")]
        public void ToString_ShowsOnlyHostPort_NeverCredentials(string Line)
        {
            string Text = Parse(Line).ToString();

            StringAssert.Contains(Text, "1.2.3.4:1080");
            StringAssert.Contains(Text, "with login");
            Assert.IsFalse(Text.Contains("hunter2"), "password leaked");
            Assert.IsFalse(Text.Contains("someuser"), "username leaked (providers often encode session ids in it)");
        }

        [TestMethod]
        public void Raw_PreservesOriginalLine()
        {
            Assert.AreEqual("socks5://1.2.3.4:1080@u:p", Parse("  socks5://1.2.3.4:1080@u:p  ").Raw);
        }

        // ---- formats adopted from the Rove report ----

        [TestMethod]
        public void ProviderListShape_HostPortUserPass_Parses()
        {
            var Entry = Parse("1.2.3.4:1080:user:pass");

            Assert.AreEqual("1.2.3.4", Entry.Host);
            Assert.AreEqual(1080, Entry.Port);
            Assert.AreEqual("user", Entry.Username);
            Assert.AreEqual("pass", Entry.Password);
            Assert.AreEqual("Http", Entry.Scheme.ToString(), "no scheme keeps the app's historical default");
        }

        [TestMethod]
        public void ProviderListShape_WithScheme_Parses()
        {
            var Entry = Parse("socks5://proxy.example.com:1080:user:pass");

            Assert.AreEqual("Socks5", Entry.Scheme.ToString());
            Assert.AreEqual("proxy.example.com", Entry.Host);
            Assert.AreEqual("pass", Entry.Password);
        }

        [TestMethod]
        public void PercentEncodedCredentials_AreDecoded()
        {
            var Entry = Parse("socks5://user%40corp:p%3Ass@1.2.3.4:1080");

            Assert.AreEqual("user@corp", Entry.Username);
            Assert.AreEqual("p:ss", Entry.Password);
        }

        [DataTestMethod]
        [DataRow("socks5://u:p@ss@1.2.3.4:1080")]   // standard layout: host is after the LAST @
        [DataRow("socks5://1.2.3.4:1080@u:p@ss")]   // legacy layout: host is before the FIRST @
        public void AtSignInPassword_IsKept(string Line)
        {
            var Entry = Parse(Line);

            Assert.AreEqual("1.2.3.4", Entry.Host);
            Assert.AreEqual("p@ss", Entry.Password);
        }

        [DataTestMethod]
        [DataRow("socks5://1.2.3.4:1080/path")]
        [DataRow("socks5://1.2.3.4:1080?x=1")]
        [DataRow("socks5://1.2.3.4:1080#frag")]
        public void PathQueryOrFragment_IsRejected(string Line)
        {
            Assert.IsFalse(ProxyEntry.TryParse(Line, out _));
        }

        [TestMethod]
        public void OverlongCredentialsOrHost_AreRejected()
        {
            string Long = new string('a', 256); // RFC 1929: at most 255 bytes

            Assert.IsFalse(ProxyEntry.TryParse($"socks5://{Long}:pass@1.2.3.4:1080", out _), "username");
            Assert.IsFalse(ProxyEntry.TryParse($"socks5://user:{Long}@1.2.3.4:1080", out _), "password");
            Assert.IsFalse(ProxyEntry.TryParse($"socks5://{new string('h', 254)}:1080", out _), "host over 253 chars");
            Assert.IsTrue(ProxyEntry.TryParse($"socks5://{new string('a', 255)}:pass@1.2.3.4:1080", out _), "255 is allowed");
        }

        // ---- canonical form ----

        [DataTestMethod]
        [DataRow("socks5://1.2.3.4:1080")]
        [DataRow("SOCKS5://1.2.3.4:1080/")]
        [DataRow("socks5h://1.2.3.4:1080")]
        [DataRow("  socks5://1.2.3.4:1080  ")]
        public void DifferentSpellings_ShareOneCanonicalUrl(string Line)
        {
            Assert.AreEqual("socks5://1.2.3.4:1080", Parse(Line).CanonicalUrl);
        }

        [TestMethod]
        public void LegacyAndStandardLayouts_AreEqual()
        {
            Assert.AreEqual(Parse("socks5://1.2.3.4:1080@u:p"), Parse("socks5://u:p@1.2.3.4:1080"));
            Assert.AreEqual(Parse("socks5://1.2.3.4:1080@u:p"), Parse("socks5://1.2.3.4:1080:u:p"));
            Assert.AreEqual(Parse("socks5://1.2.3.4:1080@u:p").GetHashCode(), Parse("socks5://u:p@1.2.3.4:1080").GetHashCode());
        }

        [DataTestMethod]
        [DataRow("socks5://u:p@1.2.3.4:1080")]
        [DataRow("socks5://user%40corp:p%3As%40s@proxy.example.com:1080")]
        [DataRow("socks4://[2001:db8::1]:1080")]
        [DataRow("http://1.2.3.4:8080")]
        public void CanonicalUrl_RoundTrips(string Line)
        {
            var Entry = Parse(Line);
            var Again = Parse(Entry.CanonicalUrl);

            Assert.AreEqual(Entry, Again);
            Assert.AreEqual(Entry.Username, Again.Username);
            Assert.AreEqual(Entry.Password, Again.Password);
        }

        // ---- error reasons (used for "line N: ..." messages) ----

        [DataTestMethod]
        [DataRow("socks5://someuser:hunter2@1.2.3.4:99999", "port")]
        [DataRow("ftp://someuser:hunter2@1.2.3.4:21", "scheme")]
        [DataRow("socks5://someuser:hunter2@1.2.3.4:1080/x", "")]
        public void Invalid_ReportsAReason_ThatNeverContainsTheCredentials(string Line, string Mentions)
        {
            Assert.IsFalse(ProxyEntry.TryParse(Line, out ProxyEntry Entry, out string Error));
            Assert.IsNull(Entry);
            Assert.IsFalse(string.IsNullOrWhiteSpace(Error));
            StringAssert.Contains(Error, Mentions);
            Assert.IsFalse(Error.Contains("hunter2"), "password leaked into the error");
            Assert.IsFalse(Error.Contains("someuser"), "username leaked into the error");
        }

        [TestMethod]
        public void Valid_HasNoError()
        {
            Assert.IsTrue(ProxyEntry.TryParse("socks5://1.2.3.4:1080", out _, out string Error));
            Assert.IsNull(Error);
        }

        [TestMethod]
        public void DifferentCredentials_AreNotEqual()
        {
            Assert.AreNotEqual(Parse("socks5://a:b@1.2.3.4:1080"), Parse("socks5://a:c@1.2.3.4:1080"));
        }
    }
}
