using System;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace RBX_Alt_Manager.Classes
{
    internal enum ProxyScheme { Http, Socks4, Socks5 }

    /// <summary>
    /// One proxy, parsed from proxies.txt, an account's "Proxy" field or the default-proxy setting.
    /// Accepted forms (no scheme = http; https = http, socks4a = socks4, socks5h = socks5):
    ///   [scheme://]host:port
    ///   [scheme://]host:port@user:pass   (original proxies.txt layout; host is before the FIRST @)
    ///   [scheme://]user:pass@host:port   (URI layout; host is after the LAST @)
    ///   [scheme://]host:port:user:pass   (provider-list layout)
    /// Credentials may be percent-encoded. IPv6 hosts need brackets. One trailing "/" is ignored.
    /// Target host names are always sent to the proxy unresolved (see <see cref="SocksBridge"/>), so socks5 and
    /// socks5h behave the same, as do socks4 and socks4a.
    /// Two entries are equal when their <see cref="CanonicalUrl"/> is equal.
    /// </summary>
    internal sealed class ProxyEntry : IEquatable<ProxyEntry>
    {
        private const int MaxCredentialBytes = 255; // RFC 1929 ULEN / PLEN
        private const int MaxHostLength = 253;

        public ProxyScheme Scheme { get; private set; }
        public string Host { get; private set; }
        public int Port { get; private set; }
        public string Username { get; private set; } = string.Empty;
        public string Password { get; private set; } = string.Empty;

        /// <summary>The original (trimmed) text. Contains the password: never log or show it.</summary>
        public string Raw { get; private set; }

        public bool HasCredentials => !string.IsNullOrEmpty(Username);

        /// <summary>
        /// The one spelling of this proxy: the route/bridge key and the value saved onto an account.
        /// Contains the password, so it must never be logged or shown; use <see cref="ToString"/> for that.
        /// </summary>
        public string CanonicalUrl => $"{SchemeName}://{(HasCredentials ? $"{Uri.EscapeDataString(Username)}:{Uri.EscapeDataString(Password)}@" : string.Empty)}{HostPort}";

        /// <summary>host:port, with brackets around IPv6 hosts.</summary>
        public string HostPort => $"{(Host.Contains(":") ? $"[{Host}]" : Host)}:{Port}";

        /// <summary>Safe for logs, UI and exception messages: scheme, host and port only, never the username or password.</summary>
        public override string ToString() => $"{SchemeName}://{HostPort}{(HasCredentials ? " (with login)" : string.Empty)}";

        public bool Equals(ProxyEntry Other) => Other != null && string.Equals(CanonicalUrl, Other.CanonicalUrl, StringComparison.Ordinal);

        public override bool Equals(object Obj) => Equals(Obj as ProxyEntry);

        public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(CanonicalUrl);

        /// <summary>
        /// How a stored proxy setting is shown anywhere a person or another program can see it (UI, dumps, web API):
        /// scheme://host:port, "(with login)" if it has credentials, or "invalid proxy" for a broken value, which
        /// blocks traffic rather than meaning "none". Blank stays blank.
        /// </summary>
        public static string Redact(string Stored)
        {
            if (string.IsNullOrWhiteSpace(Stored)) return Stored;

            return TryParse(Stored, out ProxyEntry Entry) ? Entry.ToString() : InvalidDisplay;
        }

        public const string InvalidDisplay = "invalid proxy (requests are blocked)";

        public static bool TryParse(string Text, out ProxyEntry Entry) => TryParse(Text, out Entry, out _);

        /// <summary>Parses one proxy. On failure <paramref name="Error"/> says why, without repeating the input (it may hold a password).</summary>
        public static bool TryParse(string Text, out ProxyEntry Entry, out string Error)
        {
            Entry = null;
            Error = null;

            if (string.IsNullOrWhiteSpace(Text)) { Error = "it is empty"; return false; }

            string Value = Text.Trim();

            if (Value.StartsWith("#")) { Error = "it is a comment"; return false; }

            var Result = new ProxyEntry { Raw = Value, Scheme = ProxyScheme.Http };
            int SchemeEnd = Value.IndexOf("://", StringComparison.Ordinal);

            if (SchemeEnd >= 0)
            {
                switch (Value.Substring(0, SchemeEnd).ToLowerInvariant())
                {
                    case "http": case "https": Result.Scheme = ProxyScheme.Http; break;
                    case "socks4": case "socks4a": Result.Scheme = ProxyScheme.Socks4; break;
                    case "socks5": case "socks5h": Result.Scheme = ProxyScheme.Socks5; break;
                    default: Error = "the scheme must be http, https, socks4, socks4a, socks5 or socks5h"; return false;
                }

                Value = Value.Substring(SchemeEnd + 3);
            }

            if (Value.EndsWith("/")) Value = Value.Substring(0, Value.Length - 1);

            string Host, User = string.Empty, Pass = string.Empty;
            int Port;

            if (Value.IndexOf('@') < 0)
            {
                if (!TryHostPort(Value, out Host, out Port, out Error) && !TryProviderShape(Value, out Host, out Port, out User, out Pass)) return false;
            }
            else
            {
                int First = Value.IndexOf('@'), Last = Value.LastIndexOf('@');
                string LegacyUser = null, LegacyPass = null, StdUser = null, StdPass = null;

                bool LegacyOk = TryHostPort(Value.Substring(0, First), out string LegacyHost, out int LegacyPort, out string LegacyError) && TrySplitCredentials(Value.Substring(First + 1), out LegacyUser, out LegacyPass);
                bool StandardOk = TryHostPort(Value.Substring(Last + 1), out string StdHost, out int StdPort, out string StdError) && TrySplitCredentials(Value.Substring(0, Last), out StdUser, out StdPass);

                // "user:1234@1.2.3.4:1080" parses both ways; prefer whichever side actually looks like a host.
                if (LegacyOk && (!StandardOk || LooksLikeHost(LegacyHost) || !LooksLikeHost(StdHost)))
                {
                    Host = LegacyHost; Port = LegacyPort; User = LegacyUser; Pass = LegacyPass;
                }
                else if (StandardOk)
                {
                    Host = StdHost; Port = StdPort; User = StdUser; Pass = StdPass;
                }
                else
                {
                    Error = StdError ?? LegacyError ?? "the login must be written user:pass";
                    return false;
                }
            }

            try
            {
                User = Uri.UnescapeDataString(User);
                Pass = Uri.UnescapeDataString(Pass);
            }
            catch (UriFormatException) { Error = "the login has invalid percent-encoding"; return false; }

            if (Encoding.UTF8.GetByteCount(User) > MaxCredentialBytes || Encoding.UTF8.GetByteCount(Pass) > MaxCredentialBytes)
            {
                Error = $"the username and password can be at most {MaxCredentialBytes} bytes each";
                return false;
            }

            Result.Host = Host; Result.Port = Port; Result.Username = User; Result.Password = Pass;
            Entry = Result;
            return true;
        }

        private string SchemeName => Scheme == ProxyScheme.Socks5 ? "socks5" : Scheme == ProxyScheme.Socks4 ? "socks4" : "http";

        /// <summary>host:port:user:pass (the password may itself contain ':').</summary>
        private static bool TryProviderShape(string Value, out string Host, out int Port, out string User, out string Pass)
        {
            Host = User = Pass = null; Port = 0;

            string[] Parts = Value.Split(new[] { ':' }, 4);

            if (Parts.Length != 4 || Parts[2].Length == 0) return false;
            if (!TryHostPort($"{Parts[0]}:{Parts[1]}", out Host, out Port, out _)) return false;

            User = Parts[2]; Pass = Parts[3];
            return true;
        }

        private static bool TryHostPort(string Value, out string Host, out int Port, out string Error)
        {
            Host = null; Port = 0; Error = null;

            int Colon = Value.LastIndexOf(':');

            if (Colon <= 0 || Colon == Value.Length - 1) { Error = "it needs a host and a port, like 1.2.3.4:1080"; return false; }

            Host = Value.Substring(0, Colon);

            if (Host.StartsWith("[") && Host.EndsWith("]")) // IPv6 literal: [2001:db8::1]:1080
            {
                Host = Host.Substring(1, Host.Length - 2);

                if (!IPAddress.TryParse(Host, out IPAddress Address) || Address.AddressFamily != AddressFamily.InterNetworkV6) { Error = "the bracketed host is not an IPv6 address"; return false; }
            }
            else if (Host.IndexOf(':') >= 0) { Error = "IPv6 hosts need brackets, like [2001:db8::1]:1080"; return false; }
            else if (Host.IndexOfAny(new[] { '/', '?', '#', '@', ' ', '\t', '[', ']' }) >= 0) { Error = "the host contains characters a host name cannot have"; return false; }

            if (Host.Length == 0 || Host.Length > MaxHostLength) { Error = $"the host must be 1 to {MaxHostLength} characters"; return false; }

            if (!int.TryParse(Value.Substring(Colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out Port) || Port <= 0 || Port > 65535)
            {
                Error = "the port must be a number from 1 to 65535";
                return false;
            }

            return true;
        }

        private static bool TrySplitCredentials(string Value, out string User, out string Pass)
        {
            User = Pass = string.Empty;

            int Colon = Value.IndexOf(':');

            if (Colon <= 0) return false;

            User = Value.Substring(0, Colon);
            Pass = Value.Substring(Colon + 1);

            return true;
        }

        private static bool LooksLikeHost(string Value) => Value.Contains(".") || Value.Contains(":") || Value.Equals("localhost", StringComparison.OrdinalIgnoreCase);
    }
}
