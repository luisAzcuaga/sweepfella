using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Linq;
using System.Management;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Win32;

namespace Sweepfella
{
    /// <summary>Ok: nothing to do. Note: clutter or something slowing the PC a little. Attention: stability or hardware.</summary>
    public enum HealthStatus { Ok, Note, Attention }

    /// <summary>The result of one check. Strings: health.&lt;id&gt;.name / .about / .next.</summary>
    public sealed class HealthFinding
    {
        public string Id;
        public string Area;          // remnants, startup, failures, buildup, basics
        public HealthStatus Status;
        public string Subject;       // what it's about when one check yields several findings (a task, a driver, a vendor)
        public string Found = "";
        public readonly List<string> Details = new List<string>();   // paths, dates, the items behind a count
        public string Advice;        // what to do in this particular case, when the check could tell; otherwise the check's general advice
        public HealthAction Action;  // a fix or a shortcut to the right tool; null when there is nothing to offer
        public long Bytes;           // for a finding that is about an amount (a program's memory), the amount itself
        public bool Empty;           // the check ran (or couldn't) and has nothing to show for it
        public bool DetailsInSummary; // its details are figures worth reading even when all is well (how a start breaks down)

        /// <summary>
        /// Shown in the summary instead of the list: a figure about the PC that needs nothing done. A check that
        /// looks for problems stays in the list even when it finds none, since that is where its findings show up.
        /// </summary>
        public bool InSummary { get { return HealthScanner.Figures.Contains(Id) && !Actionable; } }

        /// <summary>
        /// Whether there is something to do about it: it needs a look, or it offers a fix (a program that starts with
        /// Windows can be switched off even when nothing is wrong with it).
        /// </summary>
        public bool Actionable
        {
            get
            {
                if (Status != HealthStatus.Ok) return true;
                if (Action == null || !Action.IsFix) return false;
                return Action.PartCount == 0 || Enumerable.Range(0, Action.PartCount).Any(Action.PartCanAct);
            }
        }
    }

    /// <summary>
    /// Read-only look at what makes a Windows installation feel older than it is: pieces of removed programs that
    /// still load, everything that starts with Windows, things that fail over and over, files that only ever grow, and
    /// a few basics. Every check is a general pattern (a task whose program is gone, a driver nobody owns), never a
    /// list of known products. Nothing here changes the system.
    /// </summary>
    public static partial class HealthScanner
    {
        // Most serious first: the hardware's own state, then what keeps failing, then what can be tidied up.
        public static readonly string[] Areas = { "basics", "failures", "speed", "remnants", "environment", "startup" };

        /// <summary>The checks that report a figure rather than look for a problem; while all is well they belong in the summary.</summary>
        public static readonly HashSet<string> Figures = new HashSet<string> { "free_space", "disks", "power_plan", "start_time", "resource_use" };

        internal const string ServicesPath = @"SYSTEM\CurrentControlSet\Services";
        const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string ApprovedPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved";
        const string StartupTasksPath = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData";
        const string PackagesPath = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";

        const int RecentDays = 14, CrashDays = 30, ShutdownDays = 90;

        public static List<HealthFinding> Scan()
        {
            var all = new List<HealthFinding>();
            installed = null;
            List<TaskInfo> tasks = null;
            try { tasks = ReadTasks(); }
            catch (Exception) { }   // Task Scheduler unavailable: the checks that need it say so

            Run(all, "task_missing", "remnants", () => MissingTasks(tasks));
            Run(all, "service_missing", "remnants", MissingServices);
            Run(all, "driver_orphan", "remnants", OrphanDrivers);
            Run(all, "shellext_missing", "remnants", MissingShellExtensions);
            Run(all, "startup_orphan", "remnants", OrphanStartupEntries);
            Run(all, "env_missing", "environment", EnvironmentRemnants);
            Run(all, "env_code", "environment", EnvironmentCode);
            Run(all, "env_duplicate", "environment", EnvironmentDuplicates);
            Run(all, "path_writable", "environment", WritableSearchFolders);
            Run(all, "startup_vendor", "startup", () => StartupByVendor(tasks));
            Run(all, "shutdowns", "failures", UnexpectedShutdowns);
            Run(all, "driver_fails", "failures", FailingDrivers);
            Run(all, "service_fails", "failures", FailingServices);
            Run(all, "app_crashes", "failures", CrashingPrograms);
            Run(all, "com_timeouts", "failures", ComTimeouts);
            Run(all, "start_time", "speed", StartTime);
            Run(all, "start_delays", "speed", StartDelays);
            Run(all, "shutdown_delays", "speed", ShutdownDelays);
            Run(all, "resource_use", "speed", ResourceUse);
            Run(all, "free_space", "basics", FreeSpace);
            Run(all, "disks", "basics", Disks);
            Run(all, "power_plan", "basics", PowerPlan);
            return all;
        }

        /// <summary>For findings without a safe automatic fix: the Windows tool where it is dealt with.</summary>
        static readonly Dictionary<string, string[]> Tools = new Dictionary<string, string[]>
        {
            { "driver_fails", new[] { "devmgmt", "devmgmt.msc", "" } },
            { "service_fails", new[] { "services", "services.msc", "" } },
            { "shutdowns", new[] { "reliability", "perfmon.exe", "/rel" } },
            { "app_crashes", new[] { "reliability", "perfmon.exe", "/rel" } },
            { "com_timeouts", new[] { "apps", "ms-settings:appsfeatures", "" } },
            { "power_plan", new[] { "power", "powercfg.cpl", "" } },
        };

        /// <summary>Runs one check. A check that finds nothing still gets a row, so the list shows what was looked at.</summary>
        static List<InstalledProgram> installed;   // read once per scan, when a finding first needs its owner

        /// <summary>
        /// Points a finding at the installed program its file belongs to (the one installed in the folder the file is
        /// in), so the button leads to it in the Programs tab instead of to a Windows tool. False if nobody owns it.
        /// </summary>
        static bool OfferOwner(HealthFinding f, string file)
        {
            if (string.IsNullOrEmpty(file) || !Path.IsPathRooted(file)) return false;
            if (installed == null)
            {
                try { installed = ProgramRegistry.Read(); }
                catch (Exception) { installed = new List<InstalledProgram>(); }
            }
            var owner = installed
                .Where(p => !string.IsNullOrEmpty(p.InstallLocation) && p.InstallLocation.TrimEnd('\\').Length > 3
                            && file.StartsWith(p.InstallLocation.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(p => p.InstallLocation.Length).FirstOrDefault();
            if (owner == null) owner = OwnerByFolderName(file);
            if (owner == null) return false;
            f.Details.Add(L.T("health.detail.belongs_to", owner.Name));
            f.Action = new HealthAction { Kind = HealthActionKind.ShowProgram, Label = "show_program", Target = owner.RegistryPath };
            return true;
        }

        /// <summary>
        /// For programs that don't record where they are installed (games from launchers): the one program whose name
        /// contains the name of a folder the file is in ("…\common\Oblivion Remastered\…"). Short folder names say too
        /// little, and a name several programs share says nothing.
        /// </summary>
        static InstalledProgram OwnerByFolderName(string file)
        {
            var folders = (Path.GetDirectoryName(file) ?? "").Split('\\').Where(part => part.Length >= 8).OrderByDescending(part => part.Length);
            foreach (var folder in folders)
            {
                var named = installed.Where(p => (" " + p.Name + " ").IndexOf(" " + folder + " ", StringComparison.OrdinalIgnoreCase) >= 0).Take(2).ToList();
                if (named.Count == 1) return named[0];
            }
            return null;
        }

        static void Run(List<HealthFinding> all, string id, string area, Func<IEnumerable<HealthFinding>> check)
        {
            List<HealthFinding> found;
            try { found = check().ToList(); }
            catch (Exception)   // registry, WMI, event log and COM each fail in their own way; one broken check mustn't hide the rest
            {
                all.Add(new HealthFinding { Id = id, Area = area, Found = Capitalized(L.T("health.unavailable")), Empty = true });
                return;
            }
            if (found.Count == 0) found.Add(new HealthFinding { Found = L.T("health.none_found"), Empty = true });
            string[] tool;
            Tools.TryGetValue(id, out tool);
            foreach (var f in found)
            {
                f.Id = id;
                f.Area = area;
                f.Found = Capitalized(f.Found);   // it stands alone in its column, whatever it was put together from
                if (f.Action == null && tool != null && f.Status != HealthStatus.Ok)
                    f.Action = new HealthAction { Kind = HealthActionKind.Open, Label = "open_" + tool[0], Target = tool[1], Arguments = tool[2] };
            }
            all.AddRange(found);
        }

        // ---- Remnants: pieces of removed programs that Windows still tries to load ----

        sealed class TaskInfo
        {
            public string Path, Command, Arguments;
            public bool Enabled, AtLogon;
        }

        /// <summary>Every scheduled task the current user can see, through the Task Scheduler COM API.</summary>
        static List<TaskInfo> ReadTasks()
        {
            var list = new List<TaskInfo>();
            Type type = Type.GetTypeFromProgID("Schedule.Service");
            if (type == null) return null;
            dynamic service = Activator.CreateInstance(type);
            service.Connect();
            WalkTasks(service.GetFolder("\\"), list);
            return list;
        }

        static void WalkTasks(dynamic folder, List<TaskInfo> list)
        {
            foreach (dynamic task in folder.GetTasks(1))   // 1 = include hidden tasks
            {
                try
                {
                    string xml = (string)task.Xml;
                    var root = XDocument.Parse(xml).Root;
                    XNamespace ns = root.Name.Namespace;
                    var exec = root.Descendants(ns + "Exec").FirstOrDefault();
                    list.Add(new TaskInfo
                    {
                        Path = (string)task.Path,
                        Enabled = (bool)task.Enabled,
                        AtLogon = root.Descendants(ns + "LogonTrigger").Any() || root.Descendants(ns + "BootTrigger").Any(),
                        Command = TaskCommand(xml),
                        Arguments = exec == null ? "" : (string)exec.Element(ns + "Arguments") ?? "",
                    });
                }
                catch (Exception) { }   // a task we can't read or parse: skip it
            }
            foreach (dynamic sub in folder.GetFolders(0)) WalkTasks(sub, list);
        }

        /// <summary>The program a task runs (its first action), from the task's XML; null if it runs something else.</summary>
        internal static string TaskCommand(string xml)
        {
            var root = XDocument.Parse(xml).Root;
            XNamespace ns = root.Name.Namespace;
            var exec = root.Descendants(ns + "Exec").FirstOrDefault();
            return exec == null ? null : Environment.ExpandEnvironmentVariables(((string)exec.Element(ns + "Command") ?? "").Trim().Trim('"'));
        }

        static IEnumerable<HealthFinding> MissingTasks(List<TaskInfo> tasks)
        {
            if (tasks == null) throw new InvalidOperationException();
            // Windows' own tasks sometimes name a file this edition doesn't ship: not a remnant, and not the user's to fix.
            foreach (var t in tasks.Where(t => !t.Path.StartsWith(@"\Microsoft\Windows\", StringComparison.OrdinalIgnoreCase) && IsMissing(t.Command)).OrderBy(t => t.Path, StringComparer.OrdinalIgnoreCase))
            {
                var f = new HealthFinding { Status = HealthStatus.Note, Subject = t.Path.TrimStart('\\'), Found = L.T("health.missing_file", t.Command) };
                f.Details.Add(L.T("health.detail.task", t.Path));
                f.Details.Add(L.T(t.Enabled ? "health.detail.enabled" : "health.detail.disabled"));
                f.Action = new HealthAction { Kind = HealthActionKind.DeleteTask, Label = "delete_task", Target = t.Path };
                yield return f;
            }
        }

        static IEnumerable<HealthFinding> MissingServices()
        {
            using (var services = Registry.LocalMachine.OpenSubKey(ServicesPath))
            {
                if (services == null) yield break;
                foreach (var name in services.GetSubKeyNames())
                {
                    using (var k = services.OpenSubKey(name))
                    {
                        if (k == null) continue;
                        // Windows already removed it and only waits for a restart to drop the key (as after a driver
                        // package is deleted): nothing left to do, and deleting it again fails with error 1072.
                        if (Int(k.GetValue("DeleteFlag")) != 0) continue;
                        string image = ResolveImage(k.GetValue("ImagePath") as string);
                        if (!IsMissing(image)) continue;
                        int type = Int(k.GetValue("Type")), start = Int(k.GetValue("Start"));
                        var f = new HealthFinding { Status = HealthStatus.Note, Subject = name, Found = L.T("health.missing_file", image) };
                        f.Details.Add(L.T(type == 1 || type == 2 ? "health.detail.kind_driver" : "health.detail.kind_service"));
                        f.Details.Add(L.T(start == 4 ? "health.detail.disabled" : start <= 2 ? "health.detail.starts_with_windows" : "health.detail.starts_on_demand"));
                        f.Details.Add(@"HKLM\" + ServicesPath + "\\" + name);
                        f.Action = new HealthAction { Kind = HealthActionKind.DeleteService, Label = "delete_service", Target = name };
                        yield return f;
                    }
                }
            }
        }

        /// <summary>
        /// Drivers a program installed for itself (not for a piece of hardware) whose program is no longer there:
        /// "legacy" drivers no driver package owns, and packaged drivers attached only to virtual devices. Whether
        /// the program is still installed is a guess from names, so anything that looks alike counts as installed.
        /// </summary>
        static IEnumerable<HealthFinding> OrphanDrivers()
        {
            foreach (var d in FindOrphanDrivers(null))
            {
                long bytes = d.Bytes;
                var f = new HealthFinding
                {
                    Status = HealthStatus.Note, Subject = d.Name,
                    Found = L.T("health.driver_orphan.found", d.Maker) + "  —  " + Bytes.Format(bytes),
                    Action = new HealthAction { Kind = HealthActionKind.RemoveDriver, Label = "remove_driver", Target = d.Name },
                };
                f.Details.Add(d.Image);
                if (!string.IsNullOrWhiteSpace(d.Description)) f.Details.Add(d.Description);
                f.Details.Add(L.T("health.detail.file_date", File.GetLastWriteTime(d.Image).ToString("d MMM yyyy", L.Culture)));
                f.Details.Add(L.T(d.Devices.Count > 0 ? "health.detail.virtual_device" : "health.detail.no_device"));
                foreach (var kv in d.Packages)
                    f.Details.Add(L.T("health.detail.package", kv.Key, kv.Value == null ? "" : Path.GetFileName(kv.Value.Path) + "  (" + Bytes.Format(kv.Value.Bytes) + ")"));
                yield return f;
            }
        }

        internal sealed class StoreFolder
        {
            public string Path;
            public long Bytes;
        }

        internal sealed class OrphanDriverInfo
        {
            public string Name, Image, Maker, Description;
            public List<string> Devices = new List<string>();
            public readonly Dictionary<string, StoreFolder> Packages = new Dictionary<string, StoreFolder>(StringComparer.OrdinalIgnoreCase);   // oemNN.inf -> its store folder
            /// <summary>The driver file plus its packages in the driver store (the file is often inside one of them).</summary>
            public long Bytes
            {
                get
                {
                    long total = Packages.Values.Where(p => p != null).Sum(p => p.Bytes);
                    bool inside = Packages.Values.Any(p => p != null && Image.StartsWith(p.Path + "\\", StringComparison.OrdinalIgnoreCase));
                    try { if (!inside && File.Exists(Image)) total += new FileInfo(Image).Length; }
                    catch (IOException) { }
                    return total;
                }
            }
        }

        /// <summary>The orphan driver with this service name as it is right now, or null if it no longer qualifies.</summary>
        internal static OrphanDriverInfo OrphanDriver(string name)
        {
            return FindOrphanDrivers(name).FirstOrDefault();
        }

        static IEnumerable<OrphanDriverInfo> FindOrphanDrivers(string only)
        {
            var known = KnownSoftwareWords();
            Dictionary<string, string> folders = null;   // oemNN.inf -> store folder, built when first needed
            using (var services = Registry.LocalMachine.OpenSubKey(ServicesPath))
            {
                if (services == null) yield break;
                foreach (var name in services.GetSubKeyNames())
                {
                    if (only != null && !name.Equals(only, StringComparison.OrdinalIgnoreCase)) continue;
                    using (var k = services.OpenSubKey(name))
                    {
                        if (k == null) continue;
                        int type = Int(k.GetValue("Type"));
                        if (type != 1 && type != 2) continue;   // kernel and file-system drivers
                        string image = ResolveImage(k.GetValue("ImagePath") as string);
                        if (string.IsNullOrEmpty(image) || !File.Exists(image)) continue;

                        var owners = k.GetValue("Owners") as string[] ?? new string[0];
                        bool legacy = owners.Length == 0;
                        if (!legacy && !owners.Any(o => o.StartsWith("oem", StringComparison.OrdinalIgnoreCase))) continue;   // ships with Windows
                        var devices = DevicesOf(k);
                        if (!legacy && (devices.Count == 0 || devices.Any(id => !id.StartsWith(@"ROOT\", StringComparison.OrdinalIgnoreCase))))
                            continue;   // a hardware driver: in use by a real device, or waiting for one to be plugged in

                        FileVersionInfo info;
                        try { info = FileVersionInfo.GetVersionInfo(image); }
                        catch (IOException) { continue; }
                        string company = (info.CompanyName ?? "").Trim();
                        if (company.IndexOf("Microsoft", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                        bool genericCompany = company.Length == 0 || company.IndexOf("DDK", StringComparison.OrdinalIgnoreCase) >= 0;
                        if (legacy && company.Length == 0) continue;     // nothing to go by
                        if (InsideProgramFolder(image)) continue;        // lives in a program's own folder: that program is still there

                        var clues = new List<string> { name, Path.GetFileNameWithoutExtension(image), info.ProductName };
                        if (!genericCompany) clues.Add(company);
                        string provider = owners.Select(PackageProvider).FirstOrDefault(p => p != null);
                        clues.Add(provider);
                        if (Words(clues).Any(w => known.Any(k2 => LooksAlike(w, k2)))) continue;

                        var d = new OrphanDriverInfo
                        {
                            Name = name, Image = image, Devices = devices, Description = info.FileDescription,
                            Maker = genericCompany ? (provider ?? name) : company,
                        };
                        if (folders == null) folders = DriverStore.PublishedNames().ToDictionary(kv => kv.Value, kv => kv.Key, StringComparer.OrdinalIgnoreCase);
                        foreach (var inf in owners.Where(o => o.StartsWith("oem", StringComparison.OrdinalIgnoreCase)))
                        {
                            string folder;
                            d.Packages[inf] = folders.TryGetValue(inf, out folder) ? new StoreFolder { Path = folder, Bytes = DriverStore.SizeOf(new DirectoryInfo(folder)) } : null;
                        }
                        yield return d;
                    }
                }
            }
        }

        static List<string> DevicesOf(RegistryKey service)
        {
            var list = new List<string>();
            using (var e = service.OpenSubKey("Enum"))
            {
                if (e == null) return list;
                int count = Int(e.GetValue("Count"));
                for (int i = 0; i < count; i++)
                {
                    var id = e.GetValue(i.ToString()) as string;
                    if (id != null) list.Add(id);
                }
            }
            return list;
        }

        /// <summary>The provider a driver package (oemNN.inf) declares: "Provider = %Key%" plus that key under [Strings].</summary>
        static string PackageProvider(string inf)
        {
            string text;
            try { text = File.ReadAllText(Env.Combine(Env.Windows, "INF", inf)); }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            var m = Regex.Match(text, @"^\s*Provider\s*=\s*(.+?)\s*(;.*)?$", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            if (!m.Success) return null;
            string value = m.Groups[1].Value.Trim().Trim('"');
            if (value.Length > 2 && value.StartsWith("%") && value.EndsWith("%"))
            {
                var s = Regex.Match(text, @"^\s*" + Regex.Escape(value.Trim('%')) + @"\s*=\s*""?([^""\r\n;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                if (!s.Success) return null;
                value = s.Groups[1].Value.Trim();
            }
            return value.Length > 0 ? value : null;
        }

        static bool InsideProgramFolder(string path)
        {
            foreach (var root in new[] { Env.ProgramFiles, Env.ProgramFilesX86, Env.ProgramData, Env.UserProfile })
                if (!string.IsNullOrEmpty(root) && path.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>Words from everything that is installed: programs, their publishers, Store apps and program folders.</summary>
        static HashSet<string> KnownSoftwareWords()
        {
            var names = new List<string>();
            foreach (var p in ProgramRegistry.Read(true).Where(p => !p.EntryLeftBehind)) { names.Add(p.Name); names.Add(p.Publisher); }
            using (var packages = Registry.CurrentUser.OpenSubKey(PackagesPath))
                if (packages != null) names.AddRange(packages.GetSubKeyNames().Select(n => n.Split('_')[0]));
            foreach (var root in new[] { Env.ProgramFiles, Env.ProgramFilesX86 })
                names.AddRange(Env.SubDirs(root).Select(Path.GetFileName));
            return new HashSet<string>(Words(names), StringComparer.Ordinal);
        }

        static readonly HashSet<string> NoiseWords = new HashSet<string>(StringComparer.Ordinal)
        {
            "inc", "corp", "corporation", "ltd", "llc", "limited", "company", "gmbh", "aps", "software", "technologies", "technology",
            "device", "devices", "driver", "drivers", "the", "and", "for", "its", "affiliates", "windows", "microsoft", "provider",
            "ddk", "win", "system", "systems", "service", "services", "electronics", "semiconductor", "projects", "international",
            "group", "common", "files", "program", "programs", "app", "apps", "x64", "x86", "amd64", "bit",
        };

        static IEnumerable<string> Words(IEnumerable<string> texts)
        {
            foreach (var text in texts)
            {
                if (string.IsNullOrEmpty(text)) continue;
                foreach (var w in Regex.Split(text.ToLowerInvariant(), "[^a-z0-9]+"))
                    if (w.Length >= 3 && !NoiseWords.Contains(w)) yield return w;
            }
        }

        /// <summary>"amdxe" ↔ "amd", "hoyoprotect" ↔ "hoyoplay": one starts with the other, or both start the same way.</summary>
        static bool LooksAlike(string a, string b)
        {
            if (a.StartsWith(b, StringComparison.Ordinal) || b.StartsWith(a, StringComparison.Ordinal)) return true;
            int common = 0;
            while (common < a.Length && common < b.Length && a[common] == b[common]) common++;
            return common >= 5;
        }

        static readonly string[] ContextMenuParents =
        {
            "*", "AllFilesystemObjects", "Directory", @"Directory\Background", "Drive", "Folder",
        };

        /// <summary>Right-click menu extensions whose DLL is gone: File Explorer looks for them on every right-click.</summary>
        static IEnumerable<HealthFinding> MissingShellExtensions()
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var parent in ContextMenuParents)
            {
                string handlersPath = parent + @"\shellex\ContextMenuHandlers";
                using (var handlers = Registry.ClassesRoot.OpenSubKey(handlersPath))
                {
                    if (handlers == null) continue;
                    foreach (var name in handlers.GetSubKeyNames())
                    {
                        string clsid;
                        using (var h = handlers.OpenSubKey(name)) clsid = h == null ? null : h.GetValue("") as string;
                        if (clsid == null || !clsid.StartsWith("{")) clsid = name;
                        if (!clsid.StartsWith("{") || !seen.Add(clsid)) continue;
                        string dll;
                        using (var server = Registry.ClassesRoot.OpenSubKey(@"CLSID\" + clsid + @"\InprocServer32"))
                            dll = server == null ? null : server.GetValue("") as string;
                        if (dll == null) continue;   // registered some other way (packaged apps): nothing to check
                        dll = Environment.ExpandEnvironmentVariables(dll.Trim().Trim('"'));
                        if (!IsMissing(dll)) continue;
                        var f = new HealthFinding { Status = HealthStatus.Note, Subject = name.StartsWith("{") ? Path.GetFileName(dll) : name, Found = L.T("health.missing_file", dll) };
                        f.Details.Add(@"HKCR\" + handlersPath + "\\" + name);
                        f.Details.Add(@"HKCR\CLSID\" + clsid);
                        f.Action = new HealthAction { Kind = HealthActionKind.DeleteShellExtension, Label = "delete_menu", Target = handlersPath + "\\" + name };
                        yield return f;
                    }
                }
            }
        }

        /// <summary>
        /// Task Manager's "enabled/disabled" switches for startup entries that no longer exist. Harmless, but each
        /// one is a trace of a program that once started with Windows.
        /// </summary>
        static IEnumerable<HealthFinding> OrphanStartupEntries()
        {
            var orphans = new List<string>();
            var action = new HealthAction { Kind = HealthActionKind.DeleteStartupSwitches, Label = "delete_switches" };
            var folderItems = new HashSet<string>(StartupFolders().SelectMany(Files).Select(Path.GetFileName), StringComparer.OrdinalIgnoreCase);
            foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
            {
                string prefix = hive == RegistryHive.CurrentUser ? @"HKCU\" : @"HKLM\";
                var run64 = ValueNames(hive, RegistryView.Registry64, RunPath);
                var run32 = ValueNames(hive, RegistryView.Registry32, RunPath);
                foreach (var entry in new[]
                {
                    new { Key = "Run", Live = hive == RegistryHive.CurrentUser ? run64.Union(run32) : run64 },
                    new { Key = "Run32", Live = (IEnumerable<string>)run32 },
                    new { Key = "StartupFolder", Live = (IEnumerable<string>)folderItems },
                })
                {
                    var live = new HashSet<string>(entry.Live, StringComparer.OrdinalIgnoreCase);
                    foreach (var name in ValueNames(hive, RegistryView.Registry64, ApprovedPath + "\\" + entry.Key))
                    {
                        if (name.Length == 0 || live.Contains(name)) continue;
                        orphans.Add(name + "   (" + prefix + ApprovedPath + "\\" + entry.Key + ")");
                        var sw = new StartupSwitch { Hive = hive, Key = entry.Key, Name = name };
                        action.Switches.Add(sw);
                        action.Parts.Add(new HealthPart { Name = name, Info = sw.Where });
                    }
                }
            }
            if (orphans.Count == 0) yield break;
            var f = new HealthFinding { Status = HealthStatus.Note, Found = L.T("health.startup_orphan.found", orphans.Count), Action = action };
            f.Details.AddRange(orphans);
            yield return f;
        }

        // ---- Startup: everything other than Windows itself that starts with the PC ----

        sealed class StartupItem
        {
            public string Name, File, Source, Vendor;
            public string About;   // what it says it is: the file's own description, or the service's
            public StartupSwitch Switch;
            public string TaskPath, AppKey;
        }

        static IEnumerable<HealthFinding> StartupByVendor(List<TaskInfo> tasks)
        {
            var items = new List<StartupItem>();
            CollectRunEntries(items);
            foreach (var folder in StartupFolders())
                foreach (var file in Files(folder).Where(f => !Path.GetFileName(f).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)))
                    if (IsApproved(RegistryHive.CurrentUser, "StartupFolder", Path.GetFileName(file)) && IsApproved(RegistryHive.LocalMachine, "StartupFolder", Path.GetFileName(file)))
                        items.Add(new StartupItem
                        {
                            Name = Path.GetFileNameWithoutExtension(file), File = file, Source = "folder", Vendor = Path.GetFileNameWithoutExtension(file),
                            Switch = new StartupSwitch { Hive = folder == StartupFolders().First() ? RegistryHive.CurrentUser : RegistryHive.LocalMachine, Key = "StartupFolder", Name = Path.GetFileName(file) },
                        });
            if (tasks != null)
                foreach (var t in tasks.Where(t => t.Enabled && t.AtLogon && !string.IsNullOrEmpty(t.Command)))
                {
                    var item = Add(items, t.Path.TrimStart('\\'), Launched(t.Command, t.Arguments), "task");
                    if (item != null) item.TaskPath = t.Path;
                }
            CollectAutoServices(items);
            CollectStoreAppTasks(items);

            var vendors = MergeVendors(items.Select(i => VendorKey(i.Vendor)).Distinct().ToList());
            foreach (var g in items.GroupBy(i => vendors[VendorKey(i.Vendor)]).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal))
            {
                var f = new HealthFinding
                {
                    Status = g.Count() >= 3 ? HealthStatus.Note : HealthStatus.Ok,
                    Subject = g.OrderBy(i => VendorKey(i.Vendor) == g.Key ? 0 : 1).ThenBy(i => i.Vendor.Length).First().Vendor,
                    Found = L.T(g.Count() == 1 ? "health.startup_vendor.one" : "health.startup_vendor.many", g.Count()),
                };
                foreach (var i in g) f.Details.Add(i.Name + "  —  " + Describe(i));
                f.Action = new HealthAction { Kind = HealthActionKind.DisableStartup, Label = "disable_startup" };
                f.Action.Entries.AddRange(g.Select(i => new StartupEntry
                {
                    Name = i.Name, Info = Says(i) ? i.About : Capitalized(L.T("health.source." + i.Source)),   // the row stays short; the details pane has the rest
                    Source = i.Source, Switch = i.Switch, TaskPath = i.TaskPath, AppKey = i.AppKey,
                }));
                f.Action.Parts.AddRange(f.Action.Entries.Select(e => new HealthPart { Name = e.Name, Info = e.Info, CanAct = e.CanDisable }));
                // Only services: there is nothing to switch off from here, so it isn't something to look at, just to know.
                int switchable = f.Action.Entries.Count(e => e.CanDisable);
                if (switchable > 0 && g.Count() > 1) f.Found += "  ·  " + L.T("health.startup_vendor.switchable", switchable);
                if (switchable == 0)
                {
                    f.Status = HealthStatus.Ok;
                    f.Advice = L.T("health.startup_vendor.services_only");
                }
                yield return f;
            }
        }

        /// <summary>Adds an item unless it belongs to Windows itself (a Microsoft binary).</summary>
        static StartupItem Add(List<StartupItem> items, string name, string file, string source)
        {
            if (string.IsNullOrEmpty(file) || !Path.IsPathRooted(file) || !File.Exists(file)) return null;
            string company;
            try
            {
                var info = FileVersionInfo.GetVersionInfo(file);
                company = (info.CompanyName ?? "").Trim();
                // Built with the driver kit's sample settings: the company says nothing, the product name might.
                if (company.IndexOf("DDK", StringComparison.OrdinalIgnoreCase) >= 0) company = (info.ProductName ?? "").Replace("®", "").Trim();
            }
            catch (IOException) { return null; }
            if (company.IndexOf("Microsoft", StringComparison.OrdinalIgnoreCase) >= 0) return null;
            if (source == "service" && file.IndexOf(@"\DriverStore\", StringComparison.OrdinalIgnoreCase) >= 0) source = "driver_service";
            var item = new StartupItem { Name = name, File = file, Source = source, Vendor = company.Length > 0 ? company : name, About = SelfDescription(file) };
            items.Add(item);
            return item;
        }

        /// <summary>What a file says it is (its version resource), for telling an updater from a tray icon without knowing either.</summary>
        static string SelfDescription(string file)
        {
            try { return (FileVersionInfo.GetVersionInfo(file).FileDescription ?? "").Trim(); }
            catch (IOException) { return ""; }
        }

        /// <summary>A service's own description; the registry may store "@oem12.inf,%key%;Readable text".</summary>
        static string ServiceDescription(RegistryKey service)
        {
            foreach (var value in new[] { "Description", "DisplayName" })
            {
                string text = service.GetValue(value) as string ?? "";
                text = text.Substring(text.LastIndexOf(';') + 1).Trim();
                if (text.Length > 0 && !text.StartsWith("@")) return text;
            }
            return "";
        }

        static string Capitalized(string text)
        {
            return text.Length == 0 ? text : char.ToUpper(text[0], L.Culture) + text.Substring(1);
        }

        /// <summary>Whether an item's description adds anything to its name.</summary>
        static bool Says(StartupItem i)
        {
            return !string.IsNullOrEmpty(i.About) && !i.About.Equals(i.Name, StringComparison.OrdinalIgnoreCase)
                   && !i.About.Equals(Path.GetFileNameWithoutExtension(i.File ?? ""), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>"Name — what it is — where it starts from — file", leaving out a description that only repeats the name.</summary>
        static string Describe(StartupItem i)
        {
            return (Says(i) ? i.About + "  —  " : "") + L.T("health.source." + i.Source) + (i.File != null ? "  —  " + i.File : "");
        }

        /// <summary>What a command really starts: for "rundll32 some.dll,Entry" that is the DLL, not rundll32.</summary>
        static string Launched(string file, string args)
        {
            if (Path.GetFileName(file ?? "").Equals("rundll32.exe", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(args))
            {
                string dll = args.Trim().Split(',')[0].Trim().Trim('"');
                if (Path.IsPathRooted(dll)) return dll;
            }
            return file;
        }

        static void CollectRunEntries(List<StartupItem> items)
        {
            foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
                foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
                {
                    if (hive == RegistryHive.CurrentUser && view == RegistryView.Registry32) continue;   // same key as the 64-bit view
                    using (var baseKey = RegistryKey.OpenBaseKey(hive, view))
                    using (var run = baseKey.OpenSubKey(RunPath))
                    {
                        if (run == null) continue;
                        foreach (var name in run.GetValueNames())
                        {
                            if (!IsApproved(hive, view == RegistryView.Registry32 ? "Run32" : "Run", name)) continue;
                            string file, args;
                            Env.SplitCommand(run.GetValue(name) as string, out file, out args);
                            var item = Add(items, name, Launched(file, args), "run");
                            if (item != null) item.Switch = new StartupSwitch { Hive = hive, Key = view == RegistryView.Registry32 ? "Run32" : "Run", Name = name };
                        }
                    }
                }
        }

        /// <summary>False when the user (or Task Manager) switched this startup entry off.</summary>
        static bool IsApproved(RegistryHive hive, string key, string name)
        {
            using (var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64))
            using (var k = baseKey.OpenSubKey(ApprovedPath + "\\" + key))
            {
                var data = k == null ? null : k.GetValue(name) as byte[];
                return data == null || data.Length == 0 || (data[0] & 1) == 0;
            }
        }

        static void CollectAutoServices(List<StartupItem> items)
        {
            using (var services = Registry.LocalMachine.OpenSubKey(ServicesPath))
            {
                if (services == null) return;
                foreach (var name in services.GetSubKeyNames())
                    using (var k = services.OpenSubKey(name))
                    {
                        if (k == null || Int(k.GetValue("Start")) != 2 || (Int(k.GetValue("Type")) & 0x30) == 0) continue;   // automatic Win32 services
                        var item = Add(items, name, ResolveImage(k.GetValue("ImagePath") as string), "service");
                        string about = item == null ? "" : ServiceDescription(k);
                        if (about.Length > 0) item.About = about;
                    }
            }
        }

        /// <summary>Store apps' startup tasks that are switched on (state 2, or 4 when a policy enabled it).</summary>
        static void CollectStoreAppTasks(List<StartupItem> items)
        {
            using (var apps = Registry.CurrentUser.OpenSubKey(StartupTasksPath))
            {
                if (apps == null) return;
                foreach (var package in apps.GetSubKeyNames())
                {
                    if (package.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase) || package.StartsWith("windows.", StringComparison.OrdinalIgnoreCase)) continue;
                    using (var app = apps.OpenSubKey(package))
                    {
                        if (app == null) continue;
                        foreach (var task in app.GetSubKeyNames())
                            using (var t = app.OpenSubKey(task))
                            {
                                object state = t == null ? null : t.GetValue("State");
                                if (!(state is int) || ((int)state != 2 && (int)state != 4)) continue;
                                string family = package.Split('_')[0];
                                string appName = family.Contains('.') ? family.Substring(family.IndexOf('.') + 1) : family;
                                items.Add(new StartupItem { Name = appName, Source = "app", Vendor = appName, AppKey = StartupTasksPath + "\\" + package + "\\" + task });
                                break;
                            }
                    }
                }
            }
        }

        static readonly HashSet<string> LegalSuffixes = new HashSet<string>(StringComparer.Ordinal)
        {
            "inc", "corp", "corporation", "ltd", "llc", "limited", "company", "gmbh", "aps", "co", "sa", "ab",
        };

        /// <summary>"Advanced Micro Devices, Inc." and "Advanced Micro Devices" are the same vendor.</summary>
        static string VendorKey(string vendor)
        {
            var words = Regex.Split(vendor.ToLowerInvariant(), "[^a-z0-9]+").Where(w => w.Length > 0).ToList();
            while (words.Count > 1 && LegalSuffixes.Contains(words[words.Count - 1])) words.RemoveAt(words.Count - 1);
            return string.Join(" ", words);
        }

        /// <summary>
        /// Maps each vendor key to the one it should be grouped under: "amd" is the initials of "advanced micro
        /// devices", and "intelarcsoftware" starts with "intel".
        /// </summary>
        static Dictionary<string, string> MergeVendors(List<string> keys)
        {
            var map = keys.ToDictionary(k => k, k => k, StringComparer.Ordinal);
            foreach (var shortKey in keys.Where(k => !k.Contains(' ') && k.Length >= 3).OrderBy(k => k.Length))
                foreach (var other in keys.Where(k => k != shortKey && map[k] == k))
                {
                    string initials = new string(other.Split(' ').Select(w => w[0]).ToArray());
                    bool sameStart = shortKey.Length >= 4 && other.StartsWith(shortKey, StringComparison.Ordinal);
                    if ((other.Contains(' ') && initials == shortKey) || sameStart) map[other] = map[shortKey];
                }
            return map;
        }

        static IEnumerable<string> StartupFolders()
        {
            yield return Environment.GetFolderPath(Environment.SpecialFolder.Startup);
            yield return Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup);
        }

        // ---- Failures: things Windows records failing again and again ----

        static IEnumerable<EventRecord> Events(string log, string provider, string ids, int days)
        {
            string query = "*[System[Provider[@Name='" + provider + "'] and (" + ids + ") and TimeCreated[timediff(@SystemTime) <= " + days * 86400000L + "]]]";
            using (var reader = new EventLogReader(new EventLogQuery(log, PathType.LogName, query)))
                for (EventRecord e = reader.ReadEvent(); e != null; e = reader.ReadEvent())
                    using (e) yield return e;
        }

        static string Prop(EventRecord e, int index)
        {
            return e.Properties.Count > index ? Convert.ToString(e.Properties[index].Value) : "";
        }

        sealed class Tally
        {
            public int Count;
            public DateTime Last;
            public string Extra;
        }

        /// <summary>Counts events per subject (a device, a service, a program), keeping the latest occurrence.</summary>
        static Dictionary<string, Tally> Count(IEnumerable<EventRecord> events, Func<EventRecord, string> subject, Func<EventRecord, string> extra = null)
        {
            var tallies = new Dictionary<string, Tally>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in events)
            {
                string key = subject(e);
                if (string.IsNullOrEmpty(key)) continue;
                Tally t;
                if (!tallies.TryGetValue(key, out t)) tallies[key] = t = new Tally();
                t.Count++;
                DateTime when = e.TimeCreated ?? DateTime.MinValue;
                if (when >= t.Last) { t.Last = when; if (extra != null) t.Extra = extra(e); }
            }
            return tallies;
        }

        static HealthFinding Repeated(string subject, Tally t, int days)
        {
            var f = new HealthFinding { Status = HealthStatus.Note, Subject = subject, Found = L.T("health.times", t.Count, days) };
            f.Details.Add(L.T("health.detail.last_time", When(t.Last)));
            return f;
        }

        static IEnumerable<HealthFinding> UnexpectedShutdowns()
        {
            var when = new List<string>();
            int withCode = 0;
            foreach (var e in Events("System", "Microsoft-Windows-Kernel-Power", "EventID=41", ShutdownDays))
            {
                bool crashed = Prop(e, 0) != "0" && Prop(e, 0) != "";
                if (crashed) withCode++;
                when.Add(When(e.TimeCreated ?? DateTime.MinValue) + (crashed ? "  —  " + L.T("health.shutdowns.code", Prop(e, 0)) : ""));
            }
            var f = new HealthFinding
            {
                Status = when.Count >= 3 ? HealthStatus.Attention : when.Count > 0 ? HealthStatus.Note : HealthStatus.Ok,
                Found = when.Count == 0 ? L.T("health.shutdowns.none", ShutdownDays)
                      : L.T("health.times", when.Count, ShutdownDays) + "  " + L.T(withCode == 0 ? "health.shutdowns.no_code" : "health.shutdowns.some_code", withCode),
            };
            when.Reverse();   // the log reads oldest first
            f.Details.AddRange(when);
            yield return f;
        }

        /// <summary>Kernel-PnP 219: a device whose driver fails to load, typically on every start.</summary>
        /// <summary>
        /// Kernel-PnP 219: a driver that didn't load for a device. Whether that matters depends on the device now:
        /// one that works was only asked for too early during start-up, one with a problem code is really broken.
        /// </summary>
        static IEnumerable<HealthFinding> FailingDrivers()
        {
            var tallies = Count(Events("System", "Microsoft-Windows-Kernel-PnP", "EventID=219", RecentDays), e => Prop(e, 1),
                                e => Prop(e, 4) + "|" + Prop(e, 2));
            if (tallies.Count == 0) yield break;
            var now = DeviceProblems();
            foreach (var kv in tallies.Where(kv => kv.Value.Count >= 2).OrderByDescending(kv => kv.Value.Count))
            {
                var f = Repeated(DeviceName(kv.Key), kv.Value, RecentDays);
                int problem;
                if (now == null) { }                                    // couldn't ask: leave it as a plain repeated failure
                else if (!now.TryGetValue(kv.Key, out problem))
                {
                    f.Found += "  —  " + L.T("health.driver_fails.absent");
                    f.Advice = L.T("health.driver_fails.absent.next");
                }
                else if (problem == 0)
                {
                    f.Status = HealthStatus.Ok;
                    f.Found += "  —  " + L.T("health.driver_fails.works");
                    f.Advice = L.T("health.driver_fails.works.next");
                }
                else
                {
                    f.Status = HealthStatus.Attention;
                    f.Found += "  —  " + L.T("health.driver_fails.broken", problem);
                    string key = "health.driver_fails.code" + problem;
                    f.Advice = (L.Has(key) ? L.T(key) + " " : "") + L.T("health.driver_fails.broken.next");
                }
                var extra = (kv.Value.Extra ?? "|").Split('|');
                uint code;
                f.Details.Add(L.T("health.detail.driver", extra[0].Replace(@"\Driver\", "")) + (uint.TryParse(extra[1], out code) ? "  (0x" + code.ToString("X8") + ")" : ""));
                f.Details.Add(kv.Key);
                yield return f;
            }
        }

        /// <summary>Device Manager's problem code for every device that is present (0 = working), or null if it can't be read.</summary>
        static Dictionary<string, int> DeviceProblems()
        {
            var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using (var searcher = new ManagementObjectSearcher("SELECT DeviceID, ConfigManagerErrorCode FROM Win32_PnPEntity"))
                using (var results = searcher.Get())
                    foreach (ManagementObject o in results)
                        using (o)
                        {
                            string id = o["DeviceID"] as string;
                            if (id != null) map[id] = Convert.ToInt32(o["ConfigManagerErrorCode"] ?? 0);
                        }
            }
            catch (ManagementException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (System.Runtime.InteropServices.COMException) { return null; }
            return map;
        }

        /// <summary>A device's name as Device Manager shows it; the registry stores "@oem12.inf,%key%;Readable name".</summary>
        static string DeviceName(string instanceId)
        {
            using (var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\" + instanceId))
            {
                string name = k == null ? null : (k.GetValue("FriendlyName") as string ?? k.GetValue("DeviceDesc") as string);
                if (string.IsNullOrWhiteSpace(name)) return instanceId;
                return name.Substring(name.LastIndexOf(';') + 1).Trim();
            }
        }

        /// <summary>
        /// Service Control Manager: services that fail to start or stop with an error. The event carries the error and,
        /// as trailing binary data, the service's real name, which leads to how it starts and whose it is.
        /// </summary>
        static IEnumerable<HealthFinding> FailingServices()
        {
            var tallies = Count(Events("System", "Service Control Manager", "EventID=7000 or EventID=7023 or EventID=7024 or EventID=7031 or EventID=7034", RecentDays),
                                e => Prop(e, 0), e => ServiceKeyName(e) + "|" + (e.Id == 7031 || e.Id == 7034 ? "" : Prop(e, 1)));
            foreach (var kv in tallies.Where(kv => kv.Value.Count >= 3).OrderByDescending(kv => kv.Value.Count))
            {
                var f = Repeated(kv.Key, kv.Value, RecentDays);
                var extra = (kv.Value.Extra ?? "|").Split('|');
                string error = ErrorText(extra[1]);
                if (error != null) f.Details.Add(L.T("health.detail.error", error));
                using (var k = extra[0].Length == 0 ? null : Registry.LocalMachine.OpenSubKey(ServicesPath + "\\" + extra[0]))
                {
                    if (k == null) { yield return f; continue; }
                    string image = ResolveImage(k.GetValue("ImagePath") as string);
                    int start = Convert.ToInt32(k.GetValue("Start") ?? 3);
                    string maker = MakerOf(image);
                    bool windows = maker.IndexOf("Microsoft", StringComparison.OrdinalIgnoreCase) >= 0;
                    f.Details.Add(L.T("health.detail.service_name", extra[0]) + (maker.Length > 0 ? "  —  " + maker : ""));
                    f.Details.Add(L.T(start == 2 ? "health.detail.starts_with_windows" : start == 4 ? "health.detail.disabled" : "health.detail.starts_on_demand"));
                    if (!string.IsNullOrEmpty(image)) f.Details.Add(image);
                    if (!windows) OfferOwner(f, image);
                    // Failing on every start does nothing for anyone: offer to stop starting it. Windows' own are left to the user.
                    if (!windows && start == 2) f.Action = new HealthAction { Kind = HealthActionKind.ManualService, Label = "manual_service", Target = extra[0] };
                    if (start == 4) { f.Status = HealthStatus.Ok; f.Found += "  —  " + L.T("health.service_fails.off"); f.Advice = L.T("health.service_fails.off.next"); }
                    else if (start != 2 && kv.Value.Last < LastWritten(k))
                    {
                        // Its failures are all from before its settings last changed (it was taken out of start-up):
                        // the count is history that fades by itself, not something still happening.
                        f.Status = HealthStatus.Ok;
                        f.Found += "  —  " + L.T("health.service_fails.changed");
                        f.Advice = L.T("health.service_fails.changed.next", RecentDays);
                    }
                    else f.Advice = L.T(windows ? "health.service_fails.windows.next" : start == 2 ? "health.service_fails.auto.next" : "health.service_fails.demand.next",
                                        maker.Length > 0 ? maker : kv.Key);
                }
                yield return f;
            }
        }

        /// <summary>When a registry key was last written to (local time), or DateTime.MinValue if it can't be read.</summary>
        static DateTime LastWritten(RegistryKey key)
        {
            long time;
            if (RegQueryInfoKey(key.Handle, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out time) != 0) return DateTime.MinValue;
            return DateTime.FromFileTime(time);
        }

        [System.Runtime.InteropServices.DllImport("advapi32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        static extern int RegQueryInfoKey(Microsoft.Win32.SafeHandles.SafeRegistryHandle key, System.Text.StringBuilder className, IntPtr classLength, IntPtr reserved,
                                          IntPtr subKeys, IntPtr maxSubKeyLength, IntPtr maxClassLength, IntPtr values, IntPtr maxValueNameLength, IntPtr maxValueLength,
                                          IntPtr securityDescriptor, out long lastWriteTime);

        /// <summary>The service's key name, which Service Control Manager events carry as UTF-16 binary data after the texts.</summary>
        static string ServiceKeyName(EventRecord e)
        {
            var data = e.Properties.Count > 0 ? e.Properties[e.Properties.Count - 1].Value as byte[] : null;
            return data == null ? "" : System.Text.Encoding.Unicode.GetString(data).Trim('\0', ' ');
        }

        /// <summary>Windows' message for an error number as events give it ("%%2147500037" or "1053"); null if there is none.</summary>
        static string ErrorText(string code)
        {
            uint number;
            if (!uint.TryParse((code ?? "").TrimStart('%'), out number) || number == 0) return null;
            string text = new System.ComponentModel.Win32Exception(unchecked((int)number)).Message;
            return text + "  (0x" + number.ToString("X") + ")";
        }

        static string MakerOf(string file)
        {
            try { return string.IsNullOrEmpty(file) || !File.Exists(file) ? "" : (FileVersionInfo.GetVersionInfo(file).CompanyName ?? "").Trim(); }
            catch (IOException) { return ""; }
            catch (UnauthorizedAccessException) { return ""; }
        }

        /// <summary>
        /// Application Error 1000. The module that failed says more than the program's name: a file next to the program
        /// that stands in for one of Windows' own is an add-on (mod, overlay, injector); one in the driver store is a
        /// driver; one of Windows' own is only where the program's mistake surfaced.
        /// </summary>
        static IEnumerable<HealthFinding> CrashingPrograms()
        {
            var tallies = Count(Events("Application", "Application Error", "EventID=1000", CrashDays), e => Prop(e, 0),
                                e => Prop(e, 3) + "|" + Prop(e, 6) + "|" + Prop(e, 10) + "|" + Prop(e, 11));
            foreach (var kv in tallies.Where(kv => kv.Value.Count >= 3).OrderByDescending(kv => kv.Value.Count))
            {
                var f = Repeated(kv.Key, kv.Value, CrashDays);
                var extra = (kv.Value.Extra ?? "|||").Split('|');
                string module = extra[0], code = extra[1].ToLowerInvariant(), app = extra[2], modulePath = extra[3];
                if (module.Length > 0) f.Details.Add(L.T("health.detail.faulting_module", modulePath.Length > 0 ? modulePath : module));
                string meaning = "health.crash.code." + code;
                if (code.Length > 0) f.Details.Add(L.T("health.detail.error", (L.Has(meaning) ? L.T(meaning) + "  " : "") + "(0x" + code + ")"));

                string appDir = "", moduleDir = "";
                try { appDir = Path.GetDirectoryName(app) ?? ""; moduleDir = Path.GetDirectoryName(modulePath) ?? ""; }
                catch (ArgumentException) { }
                bool own = module.Equals(kv.Key, StringComparison.OrdinalIgnoreCase);
                bool beside = !own && appDir.Length > 0 && moduleDir.StartsWith(appDir, StringComparison.OrdinalIgnoreCase);
                if (beside && File.Exists(Path.Combine(Environment.SystemDirectory, module)))
                {
                    f.Found += "  —  " + L.T("health.app_crashes.addon", module);
                    f.Advice = L.T("health.app_crashes.addon.next", module);
                }
                else if (modulePath.IndexOf(@"\DriverStore\", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    f.Found += "  —  " + L.T("health.app_crashes.driver", module);
                    f.Advice = L.T("health.app_crashes.driver.next", module);
                }
                else if (own || beside) f.Advice = L.T("health.app_crashes.own.next");
                else if (module.Length > 0) f.Advice = L.T("health.app_crashes.windows.next", module);
                OfferOwner(f, app);
                yield return f;
            }
        }

        /// <summary>DCOM 10010: a component that is asked to start and never answers; whoever asked waits for the timeout.</summary>
        static IEnumerable<HealthFinding> ComTimeouts()
        {
            var tallies = Count(Events("System", "Microsoft-Windows-DistributedCOM", "EventID=10010", RecentDays), e => Prop(e, 0));
            foreach (var kv in tallies.Where(kv => kv.Value.Count >= 10).OrderByDescending(kv => kv.Value.Count))
            {
                string name = null;
                if (kv.Key.StartsWith("{"))
                    using (var k = Registry.ClassesRoot.OpenSubKey(@"CLSID\" + kv.Key))
                        name = k == null ? null : k.GetValue("") as string;
                var f = Repeated(string.IsNullOrWhiteSpace(name) ? kv.Key : name, kv.Value, RecentDays);
                if (!string.IsNullOrWhiteSpace(name)) f.Details.Add(kv.Key);

                // Whose it is decides what can be done: a program's leads to that program, a Store app's to its
                // settings, and Windows' own can't be removed at all.
                string package;
                string server = ComponentServer(kv.Key, out package);
                if (package != null)
                {
                    f.Details.Add(L.T("health.detail.store_app", package));
                    f.Advice = L.T("health.com_timeouts.app.next", package);
                }
                else if (server != null)
                {
                    f.Details.Add(server);
                    if (server.StartsWith(Env.Windows + "\\", StringComparison.OrdinalIgnoreCase))
                    {
                        f.Status = HealthStatus.Ok;
                        f.Found += "  —  " + L.T("health.com_timeouts.windows");
                        f.Advice = L.T("health.com_timeouts.windows.next");
                    }
                    else if (OfferOwner(f, server)) f.Advice = L.T("health.com_timeouts.program.next");
                }
                yield return f;
            }
        }

        const string WinRtPath = @"SOFTWARE\Microsoft\WindowsRuntime";

        /// <summary>
        /// The program file that serves a component named in a DCOM event, which is either a classic class id or a
        /// Windows Runtime class name; for one that a Store app registers, the app's package name instead.
        /// </summary>
        static string ComponentServer(string id, out string package)
        {
            package = null;
            if (id.StartsWith("{"))
            {
                using (var k = Registry.ClassesRoot.OpenSubKey(@"CLSID\" + id + @"\LocalServer32"))
                    if (k != null) return ResolveImage(k.GetValue("") as string);
                string appId;
                using (var k = Registry.ClassesRoot.OpenSubKey(@"CLSID\" + id)) appId = k == null ? null : k.GetValue("AppID") as string;
                if (appId == null) return null;
                string service;
                using (var k = Registry.ClassesRoot.OpenSubKey(@"AppID\" + appId)) service = k == null ? null : k.GetValue("LocalService") as string;
                if (service == null) return null;
                using (var k = Registry.LocalMachine.OpenSubKey(ServicesPath + "\\" + service))
                    return k == null ? null : ResolveImage(k.GetValue("ImagePath") as string);
            }
            string server;
            using (var k = Registry.LocalMachine.OpenSubKey(WinRtPath + @"\ActivatableClassId\" + id)) server = k == null ? null : k.GetValue("Server") as string;
            if (server != null)
                using (var k = Registry.LocalMachine.OpenSubKey(WinRtPath + @"\Server\" + server))
                {
                    string exe = k == null ? null : k.GetValue("ExePath") as string;
                    if (exe != null) return ResolveImage(exe);
                    string service = k == null ? null : k.GetValue("ServiceName") as string;
                    if (service != null)
                        using (var s = Registry.LocalMachine.OpenSubKey(ServicesPath + "\\" + service))
                            return s == null ? null : ResolveImage(s.GetValue("ImagePath") as string);
                }
            foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
                using (var packages = root.OpenSubKey(@"Software\Classes\ActivatableClasses\Package"))
                {
                    if (packages == null) continue;
                    foreach (var full in packages.GetSubKeyNames())
                        using (var k = packages.OpenSubKey(full + @"\ActivatableClassId\" + id))
                            if (k != null) { package = full.Split('_')[0]; return null; }
                }
            return null;
        }

        // ---- Basics ----

        static IEnumerable<HealthFinding> FreeSpace()
        {
            var drive = new DriveInfo(Path.GetPathRoot(Env.Windows));
            double percent = 100.0 * drive.AvailableFreeSpace / drive.TotalSize;
            yield return new HealthFinding
            {
                Status = percent < 10 ? HealthStatus.Attention : percent < 15 ? HealthStatus.Note : HealthStatus.Ok,
                Subject = drive.Name.TrimEnd('\\'),
                Found = L.T("health.free_space.found", Bytes.Format(drive.AvailableFreeSpace), Bytes.Format(drive.TotalSize), percent),
            };
        }

        /// <summary>Each physical disk's own health verdict, and TRIM for SSDs (without it they slow down as they fill).</summary>
        static IEnumerable<HealthFinding> Disks()
        {
            bool trimOff = Int(Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\FileSystem", "DisableDeleteNotification", 0)) != 0;
            using (var searcher = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", "SELECT FriendlyName, HealthStatus, MediaType FROM MSFT_PhysicalDisk"))
            using (var disks = searcher.Get())
                foreach (ManagementBaseObject disk in disks)
                {
                    int health = Convert.ToInt32(disk["HealthStatus"] ?? 0), media = Convert.ToInt32(disk["MediaType"] ?? 0);
                    bool ssd = media == 4;
                    string kind = ssd ? "SSD" : media == 3 ? "HDD" : null;
                    string verdict = L.T(health == 0 ? "health.disks.healthy" : health == 1 ? "health.disks.warning" : "health.disks.unhealthy");
                    var f = new HealthFinding
                    {
                        Status = health != 0 ? HealthStatus.Attention : ssd && trimOff ? HealthStatus.Note : HealthStatus.Ok,
                        Subject = Convert.ToString(disk["FriendlyName"]).Trim(),
                        Found = (kind != null ? kind + ", " : "") + verdict + (ssd ? ", " + L.T(trimOff ? "health.disks.trim_off" : "health.disks.trim_on") : ""),
                    };
                    yield return f;
                }
        }

        const string PowerSaver = "a1841308-3541-4fab-bc81-f71556f20b4a";
        static readonly Dictionary<string, string> PowerPlans = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { PowerSaver, "saver" }, { "381b4222-f694-41f0-9685-ff5bb260df2e", "balanced" },
            { "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c", "high" }, { "e9a42b02-d5df-448d-aa00-03f14749eb61", "ultimate" },
        };

        static IEnumerable<HealthFinding> PowerPlan()
        {
            string active = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes", "ActivePowerScheme", null) as string ?? "";
            string plan;
            if (!PowerPlans.TryGetValue(active, out plan)) plan = "custom";
            yield return new HealthFinding { Status = plan == "saver" ? HealthStatus.Note : HealthStatus.Ok, Found = L.T("health.power_plan." + plan) };
        }

        // ---- Helpers ----

        /// <summary>A moment with the month by name ("5 Dec 2026, 15:42"): 5/12 reads as May or December depending on who reads it.</summary>
        static string When(DateTime time)
        {
            return time.ToString("d MMM yyyy, HH:mm", L.Culture);
        }

        static readonly Regex ImageFile = new Regex(@"^(.+?\.(exe|sys|dll))(?=\s|$)", RegexOptions.IgnoreCase);

        /// <summary>A service's ImagePath as a real path: they come quoted, with arguments, or relative to Windows.</summary>
        internal static string ResolveImage(string imagePath)
        {
            if (string.IsNullOrWhiteSpace(imagePath)) return null;
            string s = Environment.ExpandEnvironmentVariables(imagePath.Trim());
            if (s.StartsWith("\""))
            {
                int end = s.IndexOf('"', 1);
                s = end > 0 ? s.Substring(1, end - 1) : s.Trim('"');
            }
            else
            {
                var m = ImageFile.Match(s);
                if (m.Success) s = m.Groups[1].Value;
            }
            if (s.StartsWith(@"\??\")) s = s.Substring(4);
            if (s.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase)) s = Path.Combine(Env.Windows, s.Substring(12));
            else if (s.StartsWith(@"System32\", StringComparison.OrdinalIgnoreCase) || s.StartsWith(@"SysWOW64\", StringComparison.OrdinalIgnoreCase)) s = Path.Combine(Env.Windows, s);
            return s;
        }

        /// <summary>True for a full path to a file that isn't there. Bare names ("cmd.exe") are found through PATH: not judged.</summary>
        internal static bool IsMissing(string file)
        {
            if (string.IsNullOrWhiteSpace(file) || file.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return false;
            return Path.IsPathRooted(file) && file.Length > 3 && !file.StartsWith(@"\\") && !File.Exists(file) && !Directory.Exists(file);
        }

        static int Int(object value)
        {
            if (value is int) return (int)value;
            int parsed;
            return value != null && int.TryParse(value.ToString(), out parsed) ? parsed : 0;
        }

        static List<string> ValueNames(RegistryHive hive, RegistryView view, string path)
        {
            using (var baseKey = RegistryKey.OpenBaseKey(hive, view))
            using (var k = baseKey.OpenSubKey(path))
                return k == null ? new List<string>() : k.GetValueNames().ToList();
        }

        static IEnumerable<string> Files(string dir)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return new string[0];
            try { return Directory.GetFiles(dir); }
            catch (IOException) { return new string[0]; }
            catch (UnauthorizedAccessException) { return new string[0]; }
        }

    }
}
