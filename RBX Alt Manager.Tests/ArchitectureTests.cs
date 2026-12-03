using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace RBX_Alt_Manager.Tests
{
    /// <summary>
    /// Source-level rules that keep "is every Roblox request proxied?" answerable with a test
    /// (the C# version of Rove's "agent_builder() is the only AgentBuilder").
    /// </summary>
    [TestClass]
    public class ArchitectureTests
    {
        /// <summary>
        /// Files allowed to build HttpClient / HttpClientHandler / WebClient directly, and why.
        /// None of these send a Roblox account cookie. Adding a file here should be a deliberate, reviewed choice.
        /// </summary>
        private static readonly Dictionary<string, string> DirectClientAllowlist = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [@"AccountManager.cs"] = "VC++ redistributable, GitHub release check, Roblox client-version lookup, CefSharp download",
            [@"Classes\AccountBrowser.cs"] = "captcha-solver API (third party, no Roblox cookie)",
            [@"Classes\RobloxProcess.cs"] = "GitHub raw file",
            [@"Forms\Updater.cs"] = "GitHub release download",
            [@"Forms\ServerList.cs"] = "IP geolocation API for server pings",
            [@"Classes\ProxyHealth.cs"] = "exit-IP check, always through a SocksBridge",
        };

        /// <summary>Files allowed to construct a RestClient: the shared, named clients, and ProxiedClients' per-route copies.</summary>
        private static readonly HashSet<string> RestClientConstructionAllowlist = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            @"AccountManager.cs", @"Classes\Batch.cs", @"Classes\Presence.cs", @"Forms\ServerList.cs", @"Classes\ProxiedClients.cs",
        };

        private static readonly string[] HttpVerbs = { "Execute", "Get", "Post", "Put", "Patch", "Delete", "Download" };

        // ---------------- scanner (unit-tested below, so we know it can fail) ----------------

        internal static IEnumerable<string> RestClientNames(string Source) =>
            Regex.Matches(Source, @"\bRestClient\s+(\w+)\s*[;=]").Cast<Match>().Select(M => M.Groups[1].Value);

        /// <summary>Lines that call a shared RestClient directly instead of through Http(...) or ProxiedClients.</summary>
        internal static IEnumerable<int> UnroutedCalls(string Source, IEnumerable<string> ClientNames)
        {
            var Pattern = new Regex($@"\b(?:{string.Join("|", ClientNames.Select(Regex.Escape))})\.(?:{string.Join("|", HttpVerbs)})\w*\(");
            string[] Lines = Source.Split('\n');

            for (int i = 0; i < Lines.Length; i++)
                if (Pattern.IsMatch(Lines[i])) yield return i + 1;
        }

        internal static bool BuildsDirectClient(string Source) => Regex.IsMatch(Source, @"\bnew\s+(HttpClient|HttpClientHandler|WebClient)\s*\(");

        internal static bool BuildsRestClient(string Source) => Regex.IsMatch(Source, @"\bnew\s+RestClient\s*\(");

        internal static bool SetsChromiumProxy(string Source) => Source.Contains("\"--proxy-server");

        [TestMethod]
        public void Scanner_FlagsDirectCalls_AndAcceptsRoutedOnes()
        {
            string Sample = string.Join("\n",
                "var a = MainClient.Execute(req);",                                  // 1: direct -> flagged
                "var b = await AccountManager.EconClient.ExecuteAsync(req);",        // 2: direct -> flagged
                "var c = Http(AccountManager.MainClient).Execute(req);",             // 3: routed
                "var d = await ProxiedClients.Anonymous(ThumbClient).GetAsync(r);",  // 4: routed
                "var e = acc.Http(GamesClient).Execute(req);",                       // 5: routed
                "var f = PresenceClient.PostAsync(req);");                           // 6: direct -> flagged

            var Flagged = UnroutedCalls(Sample, new[] { "MainClient", "EconClient", "ThumbClient", "GamesClient", "PresenceClient" }).ToList();

            CollectionAssert.AreEqual(new[] { 1, 2, 6 }, Flagged);
        }

        [TestMethod]
        public void Scanner_FindsRestClientDeclarations()
        {
            var Names = RestClientNames("public static RestClient MainClient;\nprivate static readonly RestClient ThumbnailAPI = new RestClient(\"x\");").ToList();

            CollectionAssert.AreEquivalent(new[] { "MainClient", "ThumbnailAPI" }, Names);
        }

        [TestMethod]
        public void Scanner_DetectsClientConstruction()
        {
            Assert.IsTrue(BuildsDirectClient("using var c = new HttpClient();"));
            Assert.IsTrue(BuildsDirectClient("var w = new WebClient ();"));
            Assert.IsFalse(BuildsDirectClient("// HttpClient is built elsewhere"));
            Assert.IsTrue(BuildsRestClient("using var API = new RestClient(\"https://apis.roblox.com/\");"));
            Assert.IsTrue(SetsChromiumProxy("Args.Add($\"--proxy-server={P}\");"));
            Assert.IsFalse(SetsChromiumProxy("/// hand to Chromium's --proxy-server."));
        }

        // ---------------- the rules, applied to the real source ----------------

        private static string SourceRoot()
        {
            string Repo = Environment.GetEnvironmentVariable("CRAM_REPO"); // set when the tests run from a build outside the repo
            if (!string.IsNullOrEmpty(Repo) && File.Exists(Path.Combine(Repo, "RBX Alt Manager.sln"))) return Path.Combine(Repo, "RBX Alt Manager");

            for (var Dir = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory); Dir != null; Dir = Dir.Parent)
                if (File.Exists(Path.Combine(Dir.FullName, "RBX Alt Manager.sln")))
                    return Path.Combine(Dir.FullName, "RBX Alt Manager");

            Assert.Inconclusive("source tree not found next to the test binaries");
            return null;
        }

        private static List<string> SourceFiles(string Root) =>
            Directory.EnumerateFiles(Root, "*.cs", SearchOption.AllDirectories)
                .Where(F => !F.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !F.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
                .ToList();

        private static string Relative(string Root, string File) => File.Substring(Root.Length).TrimStart(Path.DirectorySeparatorChar);

        [TestMethod]
        public void EveryRestCall_GoesThroughHttpOrProxiedClients()
        {
            string Root = SourceRoot();
            var Files = SourceFiles(Root);
            var Names = Files.SelectMany(F => RestClientNames(File.ReadAllText(F))).Distinct().ToList();

            Assert.IsTrue(Names.Count >= 10, $"expected to find the shared clients, found: {string.Join(", ", Names)}");

            var Violations = Files
                .Where(F => !F.EndsWith("ProxiedClients.cs"))
                .SelectMany(F => UnroutedCalls(File.ReadAllText(F), Names).Select(Line => $"{Relative(Root, F)}:{Line}"))
                .ToList();

            Assert.AreEqual(0, Violations.Count, "RestClient used without Account.Http(...) or ProxiedClients:\n" + string.Join("\n", Violations));
        }

        [TestMethod]
        public void DirectHttpClients_OnlyInAllowlistedFiles()
        {
            string Root = SourceRoot();

            var Violations = SourceFiles(Root)
                .Where(F => BuildsDirectClient(File.ReadAllText(F)) && !DirectClientAllowlist.ContainsKey(Relative(Root, F)))
                .Select(F => Relative(Root, F))
                .ToList();

            Assert.AreEqual(0, Violations.Count, "new HttpClient/WebClient outside the allowlist (route it, or allowlist it with a reason):\n" + string.Join("\n", Violations));
        }

        [TestMethod]
        public void NewRestClients_OnlyInAllowlistedFiles()
        {
            string Root = SourceRoot();

            var Violations = SourceFiles(Root)
                .Where(F => BuildsRestClient(File.ReadAllText(F)) && !RestClientConstructionAllowlist.Contains(Relative(Root, F)))
                .Select(F => Relative(Root, F))
                .ToList();

            Assert.AreEqual(0, Violations.Count, "a RestClient built outside the shared clients escapes the proxy rules (declare it next to the others and route calls through Http/ProxiedClients):\n" + string.Join("\n", Violations));
        }

        /// <summary>
        /// This build must never replace itself with an upstream release (that would silently drop the proxy work),
        /// and the upstream donation and Discord links are gone.
        /// </summary>
        [TestMethod]
        public void NoUpstreamUpdaterDonationOrDiscord()
        {
            string Root = SourceRoot();
            string[] Banned = { "/releases/latest", "/releases/tags/", "Auto Update.exe", "donate.html", "discord.gg/" };

            var Violations = SourceFiles(Root)
                .SelectMany(F => Banned.Where(File.ReadAllText(F).Contains).Select(B => $"{Relative(Root, F)}: {B}"))
                .ToList();

            Assert.AreEqual(0, Violations.Count, string.Join("\n", Violations));
        }

        [TestMethod]
        public void ChromiumProxyArgs_OnlyComeFromProxySelection()
        {
            string Root = SourceRoot();

            var Violations = SourceFiles(Root)
                .Where(F => SetsChromiumProxy(File.ReadAllText(F)) && !Relative(Root, F).Equals(@"Classes\ProxySelection.cs", StringComparison.OrdinalIgnoreCase))
                .Select(F => Relative(Root, F))
                .ToList();

            Assert.AreEqual(0, Violations.Count, "--proxy-server built outside ProxySelection (it would skip the DNS/WebRTC guards):\n" + string.Join("\n", Violations));
        }
    }
}
