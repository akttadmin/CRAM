using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace RBX_Alt_Manager
{
    /// <summary>Proxy setup and the account context-menu entries for assigning, testing and clearing proxies.</summary>
    public partial class AccountManager
    {
        private const string DefaultProxySetting = "DefaultProxy";
        private const string GameClientSetting = "ProxyGameClient";

        internal static string ProxiesPath => Path.Combine(Environment.CurrentDirectory, "proxies.txt");

        internal static int ProxyTimeoutMs => General.Exists("ProxyTimeout") ? General.Get<int>("ProxyTimeout") : 3000;

        private void SetupProxies()
        {
            ProxiedClients.UsePool = () => General.Get<bool>("UseProxies");
            ProxiedClients.PoolLines = () => File.Exists(ProxiesPath) ? File.ReadAllLines(ProxiesPath) : null;
            ProxiedClients.Accounts = () => AccountsList?.ToList() ?? new List<Account>();
            ProxiedClients.Pin = (Account, Url) => Account.SetField(AccountBrowser.ProxyFieldName, Url);

            GameProxy.Enabled = () => !General.Exists(GameClientSetting) || General.Get<bool>(GameClientSetting);
            GameProxy.Accounts = () => AccountsList?.ToList() ?? new List<Account>();
            GameProxy.Log = Message => Program.Logger.Info(Message);

            string Stored = General.Exists(DefaultProxySetting) ? General.Get<string>(DefaultProxySetting) : null;

            ProxiedClients.DefaultProxy = SecretSetting.Unprotect(Stored);

            if (!string.IsNullOrEmpty(Stored) && !SecretSetting.IsProtected(Stored)) SaveDefaultProxy(); // migrate a plaintext value

            var ProxyMenu = new ToolStripMenuItem("Proxy");

            ProxyMenu.DropDownItems.Add("Set Proxy...", null, SetProxy_Click);
            ProxyMenu.DropDownItems.Add("Test Proxy", null, TestProxy_Click);
            ProxyMenu.DropDownItems.Add("Clear Proxy", null, ClearProxy_Click);
            ProxyMenu.DropDownItems.Add(new ToolStripSeparator());
            ProxyMenu.DropDownItems.Add("Default Proxy (all other traffic)...", null, DefaultProxy_Click);
            ProxyMenu.DropDownItems.Add(new ToolStripSeparator());

            var GameClientItem = new ToolStripMenuItem("Route Roblox game client through proxy") { CheckOnClick = true, Checked = GameProxy.Enabled() };
            GameClientItem.CheckedChanged += (s, e) => { General.Set(GameClientSetting, GameClientItem.Checked ? "true" : "false"); IniSettings.Save("RAMSettings.ini"); };
            ProxyMenu.DropDownItems.Add(GameClientItem);
            ProxyMenu.DropDownItems.Add("Install WinDivert driver...", null, InstallWinDivert_Click);

            if (!Program.Elevated) ProxyMenu.DropDownItems.Add("Restart as administrator", null, RestartElevated_Click);

            int Index = AccountsStrip.Items.IndexOf(viewFieldsToolStripMenuItem);

            AccountsStrip.Items.Insert(Index >= 0 ? Index + 1 : AccountsStrip.Items.Count, ProxyMenu);
        }

        /// <summary>Downloads the pinned WinDivert release into the WinDivert folder next to the app.</summary>
        private async void InstallWinDivert_Click(object sender, EventArgs e)
        {
            string Problem = WinDivertFiles.Problem();

            if (Problem == null)
            {
                MessageBox.Show($"The WinDivert driver is installed in {WinDivertFiles.Folder}.", "WinDivert", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            if (MessageBox.Show("Routing a proxied account's Roblox client uses the WinDivert driver (https://reqrypt.org/windivert.html, LGPL).\n\n" +
                $"This downloads the official WinDivert 2.2.2 release from GitHub, checks it against pinned hashes, and installs it into:\n{WinDivertFiles.Folder}\n\n" +
                "Windows Security and other antivirus programs often flag WinDivert as a potentially unwanted tool because it can intercept network traffic. " +
                "If the install fails or the files disappear, add an exclusion for that folder only (Windows Security > Virus & threat protection > Manage settings > Exclusions).\n\nContinue?",
                "Install WinDivert driver", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

            string Result;

            try
            {
                await WinDivertFiles.InstallAsync();
                Result = WinDivertFiles.Problem() ?? $"Installed in {WinDivertFiles.Folder}.";
            }
            catch (InvalidDataException Ex) { Result = Ex.Message; }
            catch (Exception Ex) when (Ex is IOException || Ex is UnauthorizedAccessException)
            {
                Result = $"The files could not be written to {WinDivertFiles.Folder} ({Ex.Message}).\n\nIf your antivirus blocked them, add an exclusion for that folder and try again.";
            }
            catch (Exception Ex) { Result = $"The download failed: {Ex.Message}"; }

            Program.Logger.Info($"WinDivert install: {Result}");
            MessageBox.Show(Result, "Install WinDivert driver", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void RestartElevated_Click(object sender, EventArgs e)
        {
            try
            {
                using (System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Application.ExecutablePath) { Verb = "runas", UseShellExecute = true })) { }
            }
            catch (Exception) { return; } // the UAC prompt was declined

            Close();
        }

        /// <summary>
        /// Closing stops the game redirector, after which a proxied client's traffic would go out directly, so those
        /// clients are closed too (with the user's agreement). Returns false if the user cancels.
        /// </summary>
        private bool StopGameProxy()
        {
            List<int> Clients = GameProxy.ActiveClients();

            if (Clients.Count > 0)
            {
                if (MessageBox.Show($"{Clients.Count} Roblox client(s) are using their account's proxy through the account manager. " +
                    "Without it their traffic would no longer go through the proxy, so they will be closed.\n\nClose them and exit?",
                    "Roblox Account Manager", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return false;

                foreach (int Pid in Clients)
                    try { using (var P = System.Diagnostics.Process.GetProcessById(Pid)) P.Kill(); } catch (Exception) { }
            }

            GameProxy.Stop();
            return true;
        }

        /// <summary>A copied launch link would start a client outside the redirector, so it is refused for proxied accounts.</summary>
        private static bool RefuseLaunchLink(Account Account)
        {
            if (!GameProxy.Enabled() || ProxiedClients.Decide(Account).Route == ProxyRoute.Direct) return false;

            MessageBox.Show("This account has a proxy. A Roblox client started from a copied link would not be routed through it and could connect from your real IP, so the link was not copied. Use Join instead.",
                "Roblox Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return true;
        }

        /// <summary>Persists the default proxy DPAPI-encrypted (it may contain a password).</summary>
        private static void SaveDefaultProxy()
        {
            if (ProxiedClients.DefaultProxy == null) General.RemoveProperty(DefaultProxySetting);
            else General.Set(DefaultProxySetting, SecretSetting.Protect(ProxiedClients.DefaultProxy));

            IniSettings.Save("RAMSettings.ini");
        }

        private void DefaultProxy_Click(object sender, EventArgs e)
        {
            string Current = ProxiedClients.DefaultProxy != null ? ProxyEntry.Redact(ProxiedClients.DefaultProxy) : "none";
            string Input = ShowDialog($"Proxy for traffic not covered by an account's own proxy\n(game lists, thumbnails, accounts without a proxy).\nCurrent: {Current}\nBlank = none.", "Default Proxy");

            if (Input == "/UC") return; // cancelled

            ProxyEntry Entry = null;

            if (!string.IsNullOrWhiteSpace(Input) && !ProxyEntry.TryParse(Input, out Entry, out string Error))
            {
                MessageBox.Show($"That proxy could not be read: {Error}.\n\nExample: socks5://user:pass@1.2.3.4:1080", "Default Proxy", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            ProxiedClients.DefaultProxy = Entry?.CanonicalUrl;

            SaveDefaultProxy();
            ProxiedClients.Prune();
        }

        private List<Account> ProxyTargets() => SelectedAccounts != null && SelectedAccounts.Count > 0
            ? SelectedAccounts.ToList()
            : (SelectedAccount != null ? new List<Account> { SelectedAccount } : new List<Account>());

        /// <summary>
        /// One proxy per line. With several accounts selected they are assigned in order, cycling when there are
        /// fewer proxies than accounts (P1, P2, P3, P1, ...). One bad line rejects the paste and names the line.
        /// Takes effect on each account's next request or browser launch.
        /// </summary>
        private void SetProxy_Click(object sender, EventArgs e)
        {
            List<Account> Targets = ProxyTargets();

            if (Targets.Count == 0) return;

            string Who = Targets.Count == 1 ? Targets[0].Username : $"{Targets.Count} accounts";
            string Input = ShowDialog($"Proxies for {Who}, one per line (assigned in order, cycling).\ne.g. socks5://user:pass@1.2.3.4:1080 or 1.2.3.4:1080:user:pass", "Set Proxy", string.Empty, true);

            if (Input == "/UC") return; // cancelled

            if (!ProxyList.TryParse(Input.Split('\n'), out List<ProxyEntry> Entries, out string Error))
            {
                MessageBox.Show($"Nothing was changed: {Error}.\n\nAccepted forms:\n  socks5://host:port\n  socks5://user:pass@host:port\n  socks5://host:port@user:pass\n  host:port:user:pass\n  socks5://[2001:db8::1]:1080", "Set Proxy", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (Entries.Count == 0) { ClearProxy_Click(sender, e); return; }

            List<ProxyEntry> Assigned = ProxyList.RoundRobin(Entries, Targets.Count);

            for (int i = 0; i < Targets.Count; i++)
                Targets[i].Fields[AccountBrowser.ProxyFieldName] = Assigned[i].CanonicalUrl;

            SaveAccounts();
            Program.Logger.Info($"Assigned {Entries.Count} proxy(s) to {Targets.Count} account(s): {string.Join(", ", Assigned.Distinct())}");
            ProxiedClients.Prune();
        }

        private void ClearProxy_Click(object sender, EventArgs e)
        {
            List<Account> Targets = ProxyTargets().Where(A => !string.IsNullOrEmpty(A.GetField(AccountBrowser.ProxyFieldName))).ToList();

            if (Targets.Count == 0) return;

            string Then = ProxiedClients.DefaultProxy != null ? "the default proxy"
                : General.Get<bool>("UseProxies") ? "a new pick from proxies.txt"
                : "your normal connection";

            if (MessageBox.Show($"Remove the proxy from {Targets.Count} account(s)? Their traffic will use {Then}.", "Clear Proxy", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;

            foreach (Account Account in Targets)
                Account.Fields.Remove(AccountBrowser.ProxyFieldName);

            SaveAccounts();
            ProxiedClients.Prune();
        }

        private async void TestProxy_Click(object sender, EventArgs e)
        {
            List<Account> Targets = ProxyTargets();

            if (Targets.Count == 0) return;

            var Results = await Task.WhenAll(Targets.Select(TestAccountProxy));

            MessageBox.Show(string.Join("\n", Results), "Test Proxy", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        /// <summary>Reports the account's route, the tunnel latency or the exact failure, and the exit IP.</summary>
        private static async Task<string> TestAccountProxy(Account Account)
        {
            ProxyDecision Route = ProxiedClients.Decide(Account);

            if (Route.Route == ProxyRoute.Direct) return $"{Account.Username}: no proxy (direct connection)";
            if (Route.Route == ProxyRoute.Blocked) return $"{Account.Username}: BLOCKED - {Route.Reason}";

            string Source = !string.IsNullOrWhiteSpace(Account.GetField(AccountBrowser.ProxyFieldName)) ? string.Empty : Route.FromPool ? " [next pool pick]" : " [default proxy]";
            ProxyHealth.Result Health = await ProxyHealth.CheckAsync(Route.Entry, TimeoutMs: Math.Max(ProxyTimeoutMs, 5000));

            if (!Health.Ok) return $"{Account.Username}: {Route.Entry}{Source} - FAILED: {Health.Error}";

            string Ip = await ProxyHealth.GetExitIpAsync(Route.Entry, Math.Max(ProxyTimeoutMs, 5000));

            ProxyHealth.Result Udp = await ProxyHealth.CheckUdpAsync(Route.Entry, Math.Max(ProxyTimeoutMs, 5000));
            string Game = Udp.Ok ? "UDP OK (game client can use it)" : $"no UDP, game client cannot use it ({Udp.Error})";

            return $"{Account.Username}: {Route.Entry}{Source} - {Health}{(Ip != null ? $", exit IP {Ip}" : ", exit IP unknown")}, {Game}";
        }
    }
}
