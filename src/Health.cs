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
        public HealthAction Action;  // a fix or a shortcut to the right tool; null when there is nothing to offer
    }

    /// <summary>
    /// Read-only look at what makes a Windows installation feel older than it is: pieces of removed programs that
    /// still load, everything that starts with Windows, things that fail over and over, files that only ever grow, and
    /// a few basics. Every check is a general pattern (a task whose program is gone, a driver nobody owns), never a
    /// list of known products. Nothing here changes the system.
    /// </summary>
    public static class HealthScanner
    {
        public static readonly string[] Areas = { "remnants", "startup", "failures", "buildup", "basics" };

        internal const string ServicesPath = @"SYSTEM\CurrentControlSet\Services";
        const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string ApprovedPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved";
        const string StartupTasksPath = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData";
        const string PackagesPath = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";

        const int RecentDays = 14, CrashDays = 30, ShutdownDays = 90;
        const long OldDriversWorthNoting = 1L << 30, LogsWorthNoting = 500L << 20, DiskWorthNoting = 10L << 30;

        public static List<HealthFinding> Scan()
        {
            var all = new List<HealthFinding>();
            List<TaskInfo> tasks = null;
            try { tasks = ReadTasks(); }
            catch (Exception) { }   // Task Scheduler unavailable: the checks that need it say so

            Run(all, "task_missing", "remnants", () => MissingTasks(tasks));
            Run(all, "service_missing", "remnants", MissingServices);
            Run(all, "driver_orphan", "remnants", OrphanDrivers);
            Run(all, "shellext_missing", "remnants", MissingShellExtensions);
            Run(all, "startup_orphan", "remnants", OrphanStartupEntries);
            Run(all, "startup_vendor", "startup", () => StartupByVendor(tasks));
            Run(all, "shutdowns", "failures", UnexpectedShutdowns);
            Run(all, "driver_fails", "failures", FailingDrivers);
            Run(all, "service_fails", "failures", FailingServices);
            Run(all, "app_crashes", "failures", CrashingPrograms);
            Run(all, "com_timeouts", "failures", ComTimeouts);
            Run(all, "old_drivers", "buildup", OldDriverVersions);
            Run(all, "cbs_logs", "buildup", ServicingLogs);
            Run(all, "virtual_disks", "buildup", VirtualDisks);
            Run(all, "free_space", "basics", FreeSpace);
            Run(all, "disks", "basics", Disks);
            Run(all, "power_plan", "basics", PowerPlan);
            return all;
        }

        /// <summary>For findings without a safe automatic fix: the Windows tool where it is dealt with.</summary>
        static readonly Dictionary<string, string[]> Tools = new Dictionary<string, string[]>
        {
            { "driver_orphan", new[] { "devmgmt", "devmgmt.msc", "" } },
            { "driver_fails", new[] { "devmgmt", "devmgmt.msc", "" } },
            { "service_fails", new[] { "services", "services.msc", "" } },
            { "shutdowns", new[] { "reliability", "perfmon.exe", "/rel" } },
            { "app_crashes", new[] { "reliability", "perfmon.exe", "/rel" } },
            { "com_timeouts", new[] { "apps", "ms-settings:appsfeatures", "" } },
            { "old_drivers", new[] { "cleanmgr", "cleanmgr.exe", "" } },
            { "power_plan", new[] { "power", "powercfg.cpl", "" } },
        };

        /// <summary>Runs one check. A check that finds nothing still gets a row, so the list shows what was looked at.</summary>
        static void Run(List<HealthFinding> all, string id, string area, Func<IEnumerable<HealthFinding>> check)
        {
            List<HealthFinding> found;
            try { found = check().ToList(); }
            catch (Exception)   // registry, WMI, event log and COM each fail in their own way; one broken check mustn't hide the rest
            {
                all.Add(new HealthFinding { Id = id, Area = area, Found = L.T("health.unavailable") });
                return;
            }
            if (found.Count == 0) found.Add(new HealthFinding { Found = L.T("health.none_found") });
            string[] tool;
            Tools.TryGetValue(id, out tool);
            foreach (var f in found)
            {
                f.Id = id;
                f.Area = area;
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
            var known = KnownSoftwareWords();
            using (var services = Registry.LocalMachine.OpenSubKey(ServicesPath))
            {
                if (services == null) yield break;
                foreach (var name in services.GetSubKeyNames())
                {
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
                        if (!legacy && (devices.Count == 0 || devices.Any(d => !d.StartsWith(@"ROOT\", StringComparison.OrdinalIgnoreCase))))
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

                        var f = new HealthFinding
                        {
                            Status = HealthStatus.Note, Subject = name,
                            Found = L.T("health.driver_orphan.found", genericCompany ? (provider ?? name) : company),
                        };
                        f.Details.Add(image);
                        if (!string.IsNullOrWhiteSpace(info.FileDescription)) f.Details.Add(info.FileDescription.Trim());
                        f.Details.Add(L.T("health.detail.file_date", File.GetLastWriteTime(image).ToString("d", L.Culture)));
                        f.Details.Add(L.T(devices.Count > 0 ? "health.detail.virtual_device" : "health.detail.no_device"));
                        yield return f;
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
                        action.Switches.Add(new StartupSwitch { Hive = hive, Key = entry.Key, Name = name });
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
                    Found = L.T(g.Count() == 1 ? "health.startup_vendor.one" : "health.startup_vendor.many", g.Count()) + ": " + string.Join(", ", g.Select(i => i.Name)),
                };
                foreach (var i in g) f.Details.Add(i.Name + "  —  " + L.T("health.source." + i.Source) + (i.File != null ? "  —  " + i.File : ""));
                f.Action = new HealthAction { Kind = HealthActionKind.DisableStartup, Label = "disable_startup" };
                f.Action.Entries.AddRange(g.Select(i => new StartupEntry
                {
                    Name = i.Name, Info = L.T("health.source." + i.Source) + (i.File != null ? "  —  " + i.File : ""),
                    Source = i.Source, Switch = i.Switch, TaskPath = i.TaskPath, AppKey = i.AppKey,
                }));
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
            var item = new StartupItem { Name = name, File = file, Source = source, Vendor = company.Length > 0 ? company : name };
            items.Add(item);
            return item;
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
                        Add(items, name, ResolveImage(k.GetValue("ImagePath") as string), "service");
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
            f.Details.Add(L.T("health.detail.last_time", t.Last.ToString("g", L.Culture)));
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
                when.Add((e.TimeCreated ?? DateTime.MinValue).ToString("g", L.Culture) + (crashed ? "  —  " + L.T("health.shutdowns.code", Prop(e, 0)) : ""));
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
        static IEnumerable<HealthFinding> FailingDrivers()
        {
            var tallies = Count(Events("System", "Microsoft-Windows-Kernel-PnP", "EventID=219", RecentDays), e => Prop(e, 1),
                                e => Prop(e, 4) + "|" + Prop(e, 2));
            foreach (var kv in tallies.Where(kv => kv.Value.Count >= 2).OrderByDescending(kv => kv.Value.Count))
            {
                var f = Repeated(DeviceName(kv.Key), kv.Value, RecentDays);
                var extra = (kv.Value.Extra ?? "|").Split('|');
                uint code;
                f.Details.Add(L.T("health.detail.driver", extra[0].Replace(@"\Driver\", "")) + (uint.TryParse(extra[1], out code) ? "  (0x" + code.ToString("X8") + ")" : ""));
                f.Details.Add(kv.Key);
                yield return f;
            }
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

        /// <summary>Service Control Manager: services that fail to start or stop with an error.</summary>
        static IEnumerable<HealthFinding> FailingServices()
        {
            var tallies = Count(Events("System", "Service Control Manager", "EventID=7000 or EventID=7023 or EventID=7024 or EventID=7031 or EventID=7034", RecentDays),
                                e => Prop(e, 0));
            foreach (var kv in tallies.Where(kv => kv.Value.Count >= 3).OrderByDescending(kv => kv.Value.Count))
                yield return Repeated(kv.Key, kv.Value, RecentDays);
        }

        static IEnumerable<HealthFinding> CrashingPrograms()
        {
            var tallies = Count(Events("Application", "Application Error", "EventID=1000", CrashDays), e => Prop(e, 0), e => Prop(e, 3));
            foreach (var kv in tallies.Where(kv => kv.Value.Count >= 3).OrderByDescending(kv => kv.Value.Count))
            {
                var f = Repeated(kv.Key, kv.Value, CrashDays);
                if (!string.IsNullOrEmpty(kv.Value.Extra)) f.Details.Add(L.T("health.detail.faulting_module", kv.Value.Extra));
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
                yield return f;
            }
        }

        // ---- Build-up: things that only ever grow ----

        /// <summary>Windows keeps every version of a driver it ever installed; the older ones are rarely needed again.</summary>
        static IEnumerable<HealthFinding> OldDriverVersions()
        {
            string store = Env.Combine(Env.Windows, "System32", "DriverStore", "FileRepository");
            var families = Env.SubDirs(store).Select(d => new DirectoryInfo(d))
                .Where(d => d.Name.IndexOf(".inf_", StringComparison.OrdinalIgnoreCase) > 0)
                .GroupBy(d => d.Name.Substring(0, d.Name.IndexOf(".inf_", StringComparison.OrdinalIgnoreCase) + 4), StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1);
            long total = 0;
            int packages = 0;
            var lines = new List<KeyValuePair<long, string>>();
            foreach (var g in families)
            {
                var older = g.OrderByDescending(d => d.CreationTimeUtc).Skip(1).ToList();
                long bytes = older.Sum(d => SizeOf(d));
                total += bytes;
                packages += older.Count;
                lines.Add(new KeyValuePair<long, string>(bytes, L.T("health.old_drivers.line", g.Key, g.Count(), Bytes.Format(bytes))));
            }
            var f = new HealthFinding
            {
                Status = total >= OldDriversWorthNoting ? HealthStatus.Note : HealthStatus.Ok,
                Found = packages == 0 ? L.T("health.none_found") : L.T("health.old_drivers.found", Bytes.Format(total), packages),
            };
            f.Details.AddRange(lines.OrderByDescending(l => l.Key).Take(12).Select(l => l.Value));
            yield return f;
        }

        static IEnumerable<HealthFinding> ServicingLogs()
        {
            string dir = Env.Combine(Env.Windows, "Logs", "CBS");
            long bytes = Directory.Exists(dir) ? SizeOf(new DirectoryInfo(dir)) : 0;
            var f = new HealthFinding { Status = bytes >= LogsWorthNoting ? HealthStatus.Note : HealthStatus.Ok, Found = Bytes.Format(bytes) };
            f.Details.Add(dir);
            yield return f;
        }

        /// <summary>WSL and Docker disks grow as needed and never shrink by themselves, even after deleting files inside.</summary>
        static IEnumerable<HealthFinding> VirtualDisks()
        {
            var files = new List<FileInfo>();
            foreach (var package in Env.SubDirs(Env.Combine(Env.Local, "Packages")))
                files.AddRange(Vhdx(Path.Combine(package, "LocalState"), 0));
            files.AddRange(Vhdx(Env.Combine(Env.Local, "wsl"), 2));
            files.AddRange(Vhdx(Env.Combine(Env.Local, "Docker", "wsl"), 3));
            foreach (var file in files.Where(f => f.Length >= DiskWorthNoting).OrderByDescending(f => f.Length))
            {
                string owner = file.FullName.StartsWith(Env.Combine(Env.Local, "Packages") + "\\", StringComparison.OrdinalIgnoreCase)
                    ? file.Directory.Parent.Name.Split('_')[0] : file.Directory.Name;
                var f = new HealthFinding { Status = HealthStatus.Note, Subject = owner, Found = Bytes.Format(file.Length) };
                f.Details.Add(file.FullName);
                f.Action = new HealthAction
                {
                    Kind = HealthActionKind.Copy, Label = "copy_commands",
                    Target = "wsl --shutdown\r\ndiskpart\r\nselect vdisk file=\"" + file.FullName + "\"\r\ncompact vdisk\r\nexit\r\n",
                };
                yield return f;
            }
        }

        static IEnumerable<FileInfo> Vhdx(string dir, int depth)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return new FileInfo[0];
            var found = new List<FileInfo>();
            try
            {
                found.AddRange(new DirectoryInfo(dir).GetFiles("*.vhdx"));
                if (depth > 0) foreach (var sub in Directory.GetDirectories(dir)) found.AddRange(Vhdx(sub, depth - 1));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return found;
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

        static long SizeOf(DirectoryInfo dir)
        {
            long bytes = 0;
            try
            {
                foreach (var file in dir.GetFiles()) bytes += file.Length;
                foreach (var sub in dir.GetDirectories())
                    if (!Env.IsReparsePoint(sub)) bytes += SizeOf(sub);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return bytes;
        }
    }
}
