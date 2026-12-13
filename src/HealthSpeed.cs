using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;

namespace Sweepfella
{
    /// <summary>
    /// What slows the PC down, from two things Windows already keeps: its own diagnosis of each start and shutdown
    /// (which program, service or driver held it up, and for how long), and what every running process has used
    /// since it started.
    /// </summary>
    public static partial class HealthScanner
    {
        const string PerformanceLog = "Microsoft-Windows-Diagnostics-Performance/Operational";
        const int SpeedDays = 30;
        const int SlowStartMs = 60000;                  // a start that takes a minute is worth a look
        const int DelayWorthNotingMs = 1000;            // what Windows blames for less than this isn't worth chasing
        const long BackgroundMemoryWorthNoting = 1L << 30;
        const double BackgroundCpuWorthNoting = 1;      // percent of the whole processor, averaged over the time it has been running
        const int ListedByMemory = 5;

        /// <summary>One event of the performance log, as name → value.</summary>
        sealed class Timing
        {
            public int Id;
            public DateTime When;
            public Dictionary<string, string> Data;

            public string Text(string name) { string v; return Data.TryGetValue(name, out v) ? v.Trim() : ""; }
            public int Ms(string name) { int v; return int.TryParse(Text(name), out v) ? v : 0; }
        }

        /// <summary>Events of Windows' start-up and shutdown diagnosis. Reading that log needs administrator.</summary>
        static List<Timing> Timings(int firstId, int lastId)
        {
            var list = new List<Timing>();
            string query = "*[System[(EventID >= " + firstId + " and EventID <= " + lastId + ") and TimeCreated[timediff(@SystemTime) <= " + SpeedDays * 86400000L + "]]]";
            using (var reader = new EventLogReader(new EventLogQuery(PerformanceLog, PathType.LogName, query)))
                for (EventRecord e = reader.ReadEvent(); e != null; e = reader.ReadEvent())
                    using (e)
                    {
                        var t = new Timing { Id = e.Id, When = e.TimeCreated ?? DateTime.MinValue, Data = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) };
                        foreach (var d in XDocument.Parse(e.ToXml()).Descendants().Where(x => x.Name.LocalName == "Data"))
                        {
                            var name = d.Attribute("Name");
                            if (name != null) t.Data[name.Value] = d.Value;
                        }
                        list.Add(t);
                    }
            return list;
        }

        /// <summary>The log's own findings for a check, or the reason there are none (not administrator, log switched off).</summary>
        static List<Timing> TimingsOrReason(int firstId, int lastId, out HealthFinding reason)
        {
            reason = null;
            try { return Timings(firstId, lastId); }
            catch (UnauthorizedAccessException) { }
            catch (EventLogException) { if (Elevation.IsAdmin()) throw; }
            reason = new HealthFinding { Found = L.T("health.speed.needs_admin"), Empty = true };
            return null;
        }

        static string Seconds(double ms)
        {
            return L.T("health.speed.seconds", (ms / 1000).ToString(ms < 10000 ? "0.0" : "0", L.Culture));
        }

        /// <summary>How long Windows takes to start: until the desktop shows, and until it has settled afterwards.</summary>
        static IEnumerable<HealthFinding> StartTime()
        {
            HealthFinding reason;
            var starts = TimingsOrReason(100, 100, out reason);
            if (reason != null) { yield return reason; yield break; }
            starts = starts.Where(t => t.Ms("BootTime") > 0 && t.Text("BootIsRebootAfterInstall") != "true").OrderByDescending(t => t.When).ToList();
            if (starts.Count == 0) { yield return new HealthFinding { Found = L.T("health.start_time.none", SpeedDays), Empty = true }; yield break; }

            var sorted = starts.Select(t => t.Ms("BootTime")).OrderBy(ms => ms).ToList();
            int typical = sorted[sorted.Count / 2];
            var last = starts[0];
            var f = new HealthFinding
            {
                Status = typical >= SlowStartMs ? HealthStatus.Note : HealthStatus.Ok,
                Found = L.T("health.start_time.found", Seconds(typical), Seconds(sorted[0]), Seconds(sorted[sorted.Count - 1]), starts.Count, SpeedDays),
            };
            f.Details.Add(L.T("health.start_time.last", When(last.When), Seconds(last.Ms("BootTime"))));
            f.Details.Add(L.T("health.start_time.desktop", Seconds(last.Ms("MainPathBootTime"))));
            f.Details.Add(L.T("health.start_time.settling", Seconds(last.Ms("BootPostBootTime"))));
            if (last.Ms("BootNumStartupApps") > 0) f.Details.Add(L.T("health.start_time.apps", last.Ms("BootNumStartupApps")));
            f.DetailsInSummary = true;
            if (f.Status == HealthStatus.Ok) f.Advice = L.T("health.start_time.ok.next");
            yield return f;
        }

        /// <summary>What Windows itself blamed for slow starts: 101 a program, 102 a driver, 103 a service, 109 a device.</summary>
        static IEnumerable<HealthFinding> StartDelays()
        {
            return Delays(101, 110, new Dictionary<int, string> { { 101, "app" }, { 102, "driver" }, { 103, "service" }, { 109, "device" } }, "start");
        }

        /// <summary>The same for shutdowns: 201 a program, 202 a device, 203 a service.</summary>
        static IEnumerable<HealthFinding> ShutdownDelays()
        {
            return Delays(201, 210, new Dictionary<int, string> { { 201, "app" }, { 202, "device" }, { 203, "service" } }, "shutdown");
        }

        static IEnumerable<HealthFinding> Delays(int firstId, int lastId, Dictionary<int, string> kinds, string phase)
        {
            HealthFinding reason;
            var events = TimingsOrReason(firstId, lastId, out reason);
            if (reason != null) { yield return reason; yield break; }

            var culprits = events.Where(t => kinds.ContainsKey(t.Id) && t.Text("Name").Length > 0)
                .GroupBy(t => kinds[t.Id] + "|" + t.Text("Name"), StringComparer.OrdinalIgnoreCase)
                .Select(g => new { Kind = kinds[g.First().Id], Latest = g.OrderByDescending(t => t.When).First(), Count = g.Count(),
                                   Delay = g.Average(t => t.Ms("DegradationTime")), Total = g.Average(t => t.Ms("TotalTime")) })
                .Where(c => c.Count >= 2 && c.Delay >= DelayWorthNotingMs)
                .OrderByDescending(c => c.Delay * c.Count);
            foreach (var c in culprits)
            {
                string name = c.Latest.Text("FriendlyName").Length > 0 ? c.Latest.Text("FriendlyName") : c.Latest.Text("Name");
                string path = c.Latest.Text("Path"), maker = c.Latest.Text("CompanyName");
                var f = new HealthFinding
                {
                    Status = HealthStatus.Note, Subject = name,
                    Found = L.T("health.delays.found", c.Count, SpeedDays, Seconds(c.Delay)),
                };
                f.Details.Add(L.T("health.delays.kind." + c.Kind) + (maker.Length > 0 ? "  —  " + maker : ""));
                f.Details.Add(L.T("health.delays.took", Seconds(c.Total), Seconds(c.Delay)));
                f.Details.Add(L.T("health.detail.last_time", When(c.Latest.When)));
                if (path.Length > 0) f.Details.Add(path);
                else if (!name.Equals(c.Latest.Text("Name"), StringComparison.OrdinalIgnoreCase)) f.Details.Add(c.Latest.Text("Name"));

                bool windows = maker.IndexOf("Microsoft", StringComparison.OrdinalIgnoreCase) >= 0
                               || (path.Length > 0 && path.StartsWith(Env.Windows + "\\", StringComparison.OrdinalIgnoreCase) && maker.Length == 0);
                if (windows)
                {
                    f.Status = HealthStatus.Ok;
                    f.Found += "  —  " + L.T("health.com_timeouts.windows");
                    f.Advice = L.T("health.delays.windows.next");
                }
                else
                {
                    f.Advice = L.T("health.delays." + phase + "." + c.Kind + ".next");
                    OfferOwner(f, path);
                }
                yield return f;
            }
        }

        // ---- What is using the PC now ----

        sealed class Usage
        {
            public string Name, Path, Maker;
            public long Memory;
            public int Processes;
            public readonly Dictionary<string, long> Includes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);   // other programs counted in, by memory
            public TimeSpan Cpu;
            public DateTime Since = DateTime.MaxValue;
            public bool HasWindow, CpuKnown;

            /// <summary>
            /// Percent of the whole processor, averaged over the time it has been running: the scale Task Manager
            /// uses, where 100 is every core busy. Counted per core it goes past 100 as soon as two cores are used.
            /// </summary>
            public double AverageCpu
            {
                get
                {
                    double elapsed = (DateTime.Now - Since).TotalSeconds;
                    return CpuKnown && elapsed > 0 ? Cpu.TotalSeconds / elapsed * 100 / Environment.ProcessorCount : 0;
                }
            }
        }

        /// <summary>
        /// Programs by what they use: memory now, and processor time since they started (a running total every
        /// process carries, so no sampling is needed). Windows' own processes are left out: nothing can be done
        /// about them. A program with no window that still uses a lot is the kind worth a look.
        /// </summary>
        static IEnumerable<HealthFinding> ResourceUse()
        {
            var all = Usages();
            Func<Usage, bool> heavy = u => !u.HasWindow && (u.Memory >= BackgroundMemoryWorthNoting
                                           || ((DateTime.Now - u.Since).TotalMinutes >= 30 && u.AverageCpu >= BackgroundCpuWorthNoting));
            var listed = all.Where(heavy).Concat(all.OrderByDescending(u => u.Memory).Take(ListedByMemory)).Distinct().OrderByDescending(u => u.Memory);
            foreach (var u in listed)
            {
                bool flagged = heavy(u);
                var f = new HealthFinding
                {
                    Status = flagged ? HealthStatus.Note : HealthStatus.Ok, Subject = u.Name, Bytes = u.Memory,
                    Found = L.T(u.Processes == 1 ? "health.resource_use.one" : "health.resource_use.many", Bytes.Format(u.Memory), u.Processes)
                          + (u.CpuKnown && u.AverageCpu >= 0.5 ? "  ·  " + L.T("health.resource_use.cpu", u.AverageCpu.ToString(u.AverageCpu < 10 ? "0.#" : "0", L.Culture)) : "")
                          + "  ·  " + L.T(u.HasWindow ? "health.resource_use.window" : "health.resource_use.background"),
                };
                if (u.Maker.Length > 0) f.Details.Add(u.Maker);
                foreach (var part in u.Includes.OrderByDescending(i => i.Value))
                    f.Details.Add(L.T("health.resource_use.includes", part.Key, Bytes.Format(part.Value)));
                if (u.CpuKnown) f.Details.Add(L.T("health.resource_use.since", When(u.Since), Duration(u.Cpu)));
                if (u.Path != null) f.Details.Add(u.Path);
                f.Advice = L.T(flagged ? "health.resource_use.heavy.next" : u.HasWindow ? "health.resource_use.open.next" : "health.resource_use.light.next");
                OfferOwner(f, u.Path);
                yield return f;
            }
        }

        /// <summary>The programs using the most memory right now, largest first: quick enough (well under a second) to ask every few seconds.</summary>
        public static List<KeyValuePair<string, long>> MemoryByProgram(int count)
        {
            return Usages().OrderByDescending(u => u.Memory).Take(count).Select(u => new KeyValuePair<string, long>(u.Name, u.Memory)).ToList();
        }

        /// <summary>Every program that isn't Windows' own, with what all its processes use together.</summary>
        static List<Usage> Usages()
        {
            // Every process that isn't Windows' own, with what it uses.
            var running = new Dictionary<int, Running>();
            var described = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
            int self = Process.GetCurrentProcess().Id;
            foreach (var p in Process.GetProcesses())
                using (p)
                {
                    if (p.Id == self || p.Id == 0 || p.Id == 4) continue;
                    string path = ImagePath(p.Id);
                    if (path == null || path.StartsWith(Env.Windows + "\\", StringComparison.OrdinalIgnoreCase)) continue;   // Windows' own, or protected
                    string[] about;
                    if (!described.TryGetValue(path, out about)) described[path] = about = ProductAndMaker(path, p.ProcessName);
                    var r = new Running { Path = path, Product = about[0], Maker = about[1] };
                    try
                    {
                        r.Memory = p.WorkingSet64;
                        r.HasWindow = p.MainWindowHandle != IntPtr.Zero;
                        r.Cpu = p.TotalProcessorTime;
                        r.Since = p.StartTime;
                        r.CpuKnown = true;
                    }
                    catch (System.ComponentModel.Win32Exception) { }   // another user's, or elevated while Sweepfella isn't
                    catch (InvalidOperationException) { continue; }    // it ended meanwhile
                    running[p.Id] = r;
                }

            // A process with no window of its own counts for the program that started it: a browser engine embedded
            // in an app (WebView2), a launcher's helpers. One with a window (a game started from a launcher) stands alone.
            var parents = ParentIds();
            var groups = new Dictionary<string, Usage>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in running)
            {
                var owner = kv.Value;
                int id = kv.Key, parent;
                for (int depth = 0; depth < 8 && !owner.HasWindow && parents.TryGetValue(id, out parent); depth++)
                {
                    Running above;
                    if (!running.TryGetValue(parent, out above) || (above.CpuKnown && owner.CpuKnown && above.Since > owner.Since)) break;   // gone, Windows' own, or a reused id
                    owner = above;
                    id = parent;
                }
                Usage u;
                if (!groups.TryGetValue(owner.Product, out u)) groups[owner.Product] = u = new Usage { Name = owner.Product, Maker = owner.Maker, Path = owner.Path };
                var r = kv.Value;
                u.Memory += r.Memory;
                u.Processes++;
                if (r.HasWindow) u.HasWindow = true;
                if (r.CpuKnown) { u.Cpu += r.Cpu; if (r.Since < u.Since) u.Since = r.Since; u.CpuKnown = true; }
                if (!r.Product.Equals(owner.Product, StringComparison.OrdinalIgnoreCase))
                {
                    long part;
                    u.Includes.TryGetValue(r.Product, out part);
                    u.Includes[r.Product] = part + r.Memory;
                }
            }

            return groups.Values.ToList();
        }

        sealed class Running
        {
            public string Path, Product, Maker;
            public long Memory;
            public TimeSpan Cpu;
            public DateTime Since;
            public bool HasWindow, CpuKnown;
        }

        /// <summary>Which process started each process. Empty if it can't be asked; then every process stands alone.</summary>
        static Dictionary<int, int> ParentIds()
        {
            var map = new Dictionary<int, int>();
            try
            {
                using (var searcher = new System.Management.ManagementObjectSearcher("SELECT ProcessId, ParentProcessId FROM Win32_Process"))
                using (var results = searcher.Get())
                    foreach (System.Management.ManagementObject o in results)
                        using (o) map[Convert.ToInt32(o["ProcessId"])] = Convert.ToInt32(o["ParentProcessId"]);
            }
            catch (System.Management.ManagementException) { }
            catch (UnauthorizedAccessException) { }
            catch (COMException) { }
            return map;
        }

        static string Duration(TimeSpan t)
        {
            return t.TotalHours >= 1 ? L.T("health.speed.hours", (int)t.TotalHours, t.Minutes)
                 : t.TotalMinutes >= 1 ? L.T("health.speed.minutes", (int)t.TotalMinutes)
                 : Seconds(t.TotalMilliseconds);
        }

        /// <summary>What a program calls itself (so its twenty processes count as one) and who makes it.</summary>
        static string[] ProductAndMaker(string path, string processName)
        {
            try
            {
                var info = FileVersionInfo.GetVersionInfo(path);
                string product = (info.ProductName ?? "").Trim(), description = (info.FileDescription ?? "").Trim();
                return new[] { product.Length > 0 ? product : description.Length > 0 ? description : processName, (info.CompanyName ?? "").Trim() };
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return new[] { processName, "" };
        }

        /// <summary>A process's program file, asked in the way that also works for processes this user can't open fully; null if it can't be known.</summary>
        static string ImagePath(int pid)
        {
            IntPtr handle = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
            if (handle == IntPtr.Zero) return null;
            try
            {
                var buffer = new StringBuilder(1024);
                int size = buffer.Capacity;
                return QueryFullProcessImageName(handle, 0, buffer, ref size) ? buffer.ToString() : null;
            }
            finally { CloseHandle(handle); }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr OpenProcess(int access, bool inherit, int pid);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder name, ref int size);

        [DllImport("kernel32.dll")]
        static extern bool CloseHandle(IntPtr handle);
    }
}
