using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Process id to route, fast enough for every packet: a process's name (and, for Roblox, its command line) is
    /// read once per TtlMs; the account's proxy decision is made on every call, so a changed proxy applies at once.
    /// Processes started by a Roblox client (WebView2 pages and their children) follow that client's route, since
    /// they do not carry its tracker id. Thread-safe.
    /// </summary>
    internal sealed class ProcessRoutes
    {
        private sealed class Info
        {
            public string Image, CommandLine;
            public int? Parent;
            public long ReadAt;
            public GameAction LastAction;
        }

        private const int MaxAncestors = 4;

        private readonly Func<int, string> ImageOf, CommandLineOf;
        private readonly Func<int, int?> ParentOf;
        private readonly Func<IEnumerable<Account>> Accounts;
        private readonly Func<Account, ProxyDecision> Decide;
        private readonly Func<long> NowMs;
        private readonly int TtlMs;
        private readonly Dictionary<int, Info> Known = new Dictionary<int, Info>();

        /// <param name="ParentOf">The process that started this one (only if it is still that process), or null.</param>
        public ProcessRoutes(Func<int, string> ImageOf, Func<int, string> CommandLineOf, Func<IEnumerable<Account>> Accounts, Func<Account, ProxyDecision> Decide, Func<long> NowMs, int TtlMs = 10000, Func<int, int?> ParentOf = null)
        {
            this.ParentOf = ParentOf ?? (_ => null);
            this.ImageOf = ImageOf;
            this.CommandLineOf = CommandLineOf;
            this.Accounts = Accounts;
            this.Decide = Decide;
            this.NowMs = NowMs;
            this.TtlMs = TtlMs;
        }

        /// <summary>Reads real processes: name from the process list, command line through WMI (Roblox only).</summary>
        public static ProcessRoutes ForThisMachine(Func<IEnumerable<Account>> Accounts, Func<Account, ProxyDecision> Decide) => new ProcessRoutes(
            Pid => { try { using (var P = Process.GetProcessById(Pid)) return P.ProcessName; } catch (Exception) { return null; } },
            Pid => { try { using (var P = Process.GetProcessById(Pid)) return P.GetCommandLine(); } catch (Exception) { return null; } },
            Accounts, Decide, () => Environment.TickCount & int.MaxValue, ParentOf: LiveParentOf);

        private Info Get(int Pid, long Now)
        {
            lock (Known)
            {
                if (!Known.TryGetValue(Pid, out Info I) || Now - I.ReadAt > TtlMs)
                {
                    string Image = ImageOf(Pid);
                    bool Roblox = GameRouting.IsRoblox(Image);
                    Known[Pid] = I = new Info { Image = Image, CommandLine = Roblox ? CommandLineOf(Pid) : null, Parent = Image == null || Roblox ? null : ParentOf(Pid), ReadAt = Now };
                }

                return I;
            }
        }

        public GameRoute RouteOf(int Pid)
        {
            long Now = NowMs();
            Info I = Get(Pid, Now);

            if (GameRouting.IsRoblox(I.Image)) return RouteOfRoblox(I);

            // Started (directly or a few levels down) by a Roblox client?
            Info Current = I;

            for (int Depth = 0; Depth < MaxAncestors && Current.Parent is int ParentPid && ParentPid != Pid; Depth++)
            {
                Current = Get(ParentPid, Now);
                if (GameRouting.IsRoblox(Current.Image)) return RouteOfRoblox(Current);
            }

            return GameRoute.Pass;
        }

        private GameRoute RouteOfRoblox(Info I)
        {
            GameRoute Route;

            try { Route = GameRouting.ForProcess(I.Image, I.CommandLine, Accounts().ToList(), Decide); }
            catch (Exception) { Route = GameRoute.Blocked("the account list could not be read"); }

            I.LastAction = Route.Action;
            return Route;
        }

        [DllImport("ntdll.dll")]
        private static extern int NtQueryInformationProcess(IntPtr Process, int InfoClass, ref BasicInformation Info, int Size, out int ReturnLength);

        [StructLayout(LayoutKind.Sequential)]
        private struct BasicInformation
        {
            public IntPtr ExitStatus, PebBaseAddress, AffinityMask, BasePriority, UniqueProcessId, InheritedFromUniqueProcessId;
        }

        /// <summary>The parent process id, if that process still exists and started before this one (process ids are reused).</summary>
        private static int? LiveParentOf(int Pid)
        {
            try
            {
                using (var P = Process.GetProcessById(Pid))
                {
                    var Info = new BasicInformation();
                    if (NtQueryInformationProcess(P.Handle, 0, ref Info, Marshal.SizeOf(Info), out _) != 0) return null;

                    int Parent = Info.InheritedFromUniqueProcessId.ToInt32();

                    using (var Q = Process.GetProcessById(Parent))
                        return Q.StartTime <= P.StartTime ? Parent : (int?)null;
                }
            }
            catch (Exception) { return null; }
        }

        /// <summary>Roblox processes last routed through a proxy or blocked, that are still running.</summary>
        public IEnumerable<int> Active(Func<int, bool> IsRunning)
        {
            List<int> Pids;
            lock (Known) Pids = Known.Where(K => K.Value.LastAction != GameAction.Pass).Select(K => K.Key).ToList();
            return Pids.Where(IsRunning).ToList();
        }
    }
}
