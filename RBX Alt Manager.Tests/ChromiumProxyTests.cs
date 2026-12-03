using Microsoft.VisualStudio.TestTools.UnitTesting;
using PuppeteerSharp;
using RBX_Alt_Manager.Classes;
using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using static RBX_Alt_Manager.Tests.ProxyWireTests;

namespace RBX_Alt_Manager.Tests
{
    /// <summary>
    /// Real Chromium against the loopback fake SOCKS server, wired up exactly as the account browser does it
    /// (<see cref="ProxySelection.ChromiumArgs"/> + <see cref="AccountBrowser.UseBridge"/>).
    /// Chromium is cached in %LOCALAPPDATA%\CRAM-test-chromium; set CRAM_CHROMIUM_TESTS=1 to let a run download it
    /// (the app downloads the same build on first use). Without it these tests are Inconclusive, not skipped silently.
    /// </summary>
    [TestClass]
    public class ChromiumProxyTests
    {
        private static readonly string ChromiumFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CRAM-test-chromium");

        [ClassInitialize]
        public static void Init(TestContext _) =>
            RuntimeHelpers.RunModuleConstructor(typeof(SocksBridge).Module.ModuleHandle); // the app embeds PuppeteerSharp (Costura); this installs its resolver

        private static async Task<string> ChromiumPath()
        {
            var Fetcher = new BrowserFetcher(new BrowserFetcherOptions { Path = ChromiumFolder, Product = Product.Chrome });
            var Revision = Fetcher.RevisionInfo(BrowserFetcher.DefaultChromiumRevision);

            if (!Revision.Local)
            {
                if (Environment.GetEnvironmentVariable("CRAM_CHROMIUM_TESTS") != "1")
                    Assert.Inconclusive($"Chromium is not cached in {ChromiumFolder}; set CRAM_CHROMIUM_TESTS=1 to download it.");

                Revision = await Fetcher.DownloadAsync(BrowserFetcher.DefaultChromiumRevision);
            }

            return Revision.ExecutablePath;
        }

        private static async Task Browse(FakeSocksServer Fake, bool UseTheSecret)
        {
            using (var Bridge = new SocksBridge(Entry($"socks5://127.0.0.1:{Fake.Port}")))
            using (var Browser = await Puppeteer.LaunchAsync(new LaunchOptions { Headless = true, ExecutablePath = await ChromiumPath(), Args = ProxySelection.ChromiumArgs(Bridge.Authority).ToArray() }))
            {
                var Page = (Page)(await Browser.PagesAsync())[0];

                if (UseTheSecret) await AccountBrowser.UseBridge((Browser)Browser, Page, Bridge);

                try { await Page.GoToAsync("https://leak-check.invalid/", 15000); } catch (Exception) { /* the fake refuses every tunnel */ }
            }
        }

        [TestMethod, TestCategory("Chromium")]
        public async Task Chromium_AnswersTheBridgesLogin_AndSendsTheNameUnresolved()
        {
            using (var Fake = new FakeSocksServer())
            {
                await Browse(Fake, UseTheSecret: true);

                SocksRequest R = await SingleSeen(Fake);

                Assert.AreEqual(3, R.AddressType, "ATYP 3: Chromium did not resolve the name locally");
                Assert.AreEqual("leak-check.invalid", R.Host);
                Assert.AreEqual(443, R.Port);
            }
        }

        [TestMethod, TestCategory("Chromium")]
        public async Task Chromium_WithoutTheSecret_GetsNowhere()
        {
            using (var Fake = new FakeSocksServer())
            {
                await Browse(Fake, UseTheSecret: false);

                await Task.Delay(300);
                Assert.AreEqual(0, Fake.Seen.Count, "the bridge let an unauthenticated browser through");
            }
        }
    }
}
