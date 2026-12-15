using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Sweepfella
{
    /// <summary>
    /// The environment variables Windows keeps in the registry (for this account, for all users, and per service):
    /// entries that point at what is gone, variables that make programs load or run something, and folders in the
    /// machine-wide PATH that an account without rights could plant a file in. Read-only.
    /// </summary>
    public static partial class HealthScanner
    {
        const string UserEnvironmentPath = "Environment";
        const string MachineEnvironmentPath = @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment";

        sealed class EnvVar
        {
            public string Name, Raw, Value;   // Value: what programs get, i.e. expanded only when Windows would expand it
            public string Where;              // the registry key it is set in
            public bool Machine;
            public bool Expandable;           // Windows replaces %NAME% in it
            public string Service;            // set for one service only
            /// <summary>Which variable this is and the registry key it is stored in, for the details of a finding.</summary>
            public string KeyLine { get { return L.T("health.env.key", Name, Scope, Where); } }
            public bool IsPath { get { return Name.Equals("Path", StringComparison.OrdinalIgnoreCase); } }
            public string Scope
            {
                get { return Service != null ? L.T("health.env.service", Service) : Machine ? L.T("health.env.machine") : L.T("health.env.user", Environment.UserName); }
            }
        }

        static List<EnvVar> ReadEnvironment(bool withServices)
        {
            var vars = new List<EnvVar>();
            ReadEnvironmentKey(vars, RegistryHive.LocalMachine, MachineEnvironmentPath);
            ReadEnvironmentKey(vars, RegistryHive.CurrentUser, UserEnvironmentPath);
            if (!withServices) return vars;
            using (var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (var services = baseKey.OpenSubKey(ServicesPath))
            {
                if (services == null) return vars;
                foreach (var name in services.GetSubKeyNames())
                {
                    string[] lines;
                    try
                    {
                        using (var k = services.OpenSubKey(name)) lines = k == null ? null : k.GetValue("Environment") as string[];
                    }
                    catch (Exception) { continue; }   // a service key this account may not read
                    foreach (var line in lines ?? new string[0])
                    {
                        int eq = line.IndexOf('=', 1);
                        if (eq < 0) continue;
                        string raw = line.Substring(eq + 1);
                        vars.Add(new EnvVar
                        {
                            Name = line.Substring(0, eq), Raw = raw, Value = Environment.ExpandEnvironmentVariables(raw), Machine = true, Expandable = true, Service = name,
                            Where = @"HKLM\" + ServicesPath + "\\" + name + @"\Environment",
                        });
                    }
                }
            }
            return vars;
        }

        static void ReadEnvironmentKey(List<EnvVar> vars, RegistryHive hive, string path)
        {
            using (var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64))
            using (var k = baseKey.OpenSubKey(path))
            {
                if (k == null) return;
                foreach (var name in k.GetValueNames())
                {
                    string raw = k.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                    if (name.Length == 0 || string.IsNullOrWhiteSpace(raw)) continue;
                    // Windows only replaces %NAME% in values stored as expandable; in a plain one it stays as typed.
                    bool expandable = k.GetValueKind(name) == RegistryValueKind.ExpandString;
                    vars.Add(new EnvVar
                    {
                        Name = name, Raw = raw, Value = expandable ? Environment.ExpandEnvironmentVariables(raw) : raw,
                        Machine = hive == RegistryHive.LocalMachine, Expandable = expandable,
                        Where = (hive == RegistryHive.LocalMachine ? @"HKLM\" : @"HKCU\") + path,
                    });
                }
            }
        }

        static readonly Regex RootedPath = new Regex(@"^[A-Za-z]:[\\/]");
        static readonly Regex StartsWithVariable = new Regex(@"^%[^%;]+%([\\/]|$)");

        static List<string> Entries(string value)
        {
            return value.Split(';').Select(e => e.Trim().Trim('"').Trim()).Where(e => e.Length > 0).ToList();
        }

        /// <summary>A folder on a drive that isn't a disk of this PC (network, removable, unplugged) may simply be away.</summary>
        static bool OnFixedDrive(string path)
        {
            try
            {
                var drive = new DriveInfo(path.Substring(0, 1));
                return drive.DriveType == DriveType.Fixed && drive.IsReady;
            }
            catch (Exception) { return false; }
        }

        static bool Gone(string path)
        {
            if (!RootedPath.IsMatch(path) || !OnFixedDrive(path)) return false;
            try { return !Directory.Exists(path) && !File.Exists(path); }
            catch (Exception) { return false; }
        }

        // The most serious first.
        static readonly string[] Reasons = { "writable", "creatable", "personal", "relative", "missing", "undefined", "not_expanded" };

        /// <summary>One entry of a variable as a row under its finding: the entry, then what is wrong with it and where it is.</summary>
        static HealthPart EntryLine(EnvVar v, string entry, string reason)
        {
            return new HealthPart { Name = entry, Info = L.T("health.env.entry", Capitalized(L.T("health.env.reason." + reason)), v.Name, v.Scope), CanAct = false, Rank = Array.IndexOf(Reasons, reason), Source = v };
        }

        /// <summary>
        /// A finding whose entries show as rows under it. There is nothing to tick: they are dealt with in Windows'
        /// own dialog, which the button opens.
        /// </summary>
        /// <summary>
        /// Windows' own dialog for editing variables. Its system half is greyed out unless it is started as
        /// administrator, so that is how it is started when a system variable is what needs editing.
        /// </summary>
        static HealthAction EnvironmentDialog(bool system)
        {
            return new HealthAction { Kind = HealthActionKind.Open, Label = "open_environment", Target = "rundll32.exe", Arguments = "sysdm.cpl,EditEnvironmentVariables", Elevated = system };
        }

        static HealthFinding EntriesFinding(string found, List<HealthPart> entries)
        {
            var action = EnvironmentDialog(entries.Any(p => ((EnvVar)p.Source).Machine));
            action.Parts.AddRange(entries.OrderBy(p => p.Rank));   // a stable sort: within a reason, the order they are searched in
            var f = new HealthFinding { Status = HealthStatus.Note, Found = found, Action = action };
            f.Details.AddRange(entries.Select(p => ((EnvVar)p.Source).KeyLine).Distinct());
            return f;
        }

        // ---- Entries that lead nowhere ----

        /// <summary>
        /// In PATH and in every other variable that holds paths: folders and files that no longer exist, and %NAME%
        /// that never gets replaced (the variable isn't defined, or the value is stored as plain text). Whether a
        /// variable holds paths is read from its value, not from a list of names.
        /// </summary>
        static IEnumerable<HealthFinding> EnvironmentRemnants()
        {
            var lines = new List<HealthPart>();
            var system = SystemValues();
            foreach (var v in ReadEnvironment(false))
            {
                // What the next check reports with its own explanation isn't repeated here.
                if (system.ContainsKey(v.Name) || LoadedFiles.Contains(v.Name) || v.Name.Equals(LogonScript, StringComparison.OrdinalIgnoreCase)) continue;
                var entries = Entries(v.Value);
                if (!HoldsPaths(v, entries)) continue;
                foreach (var e in entries.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (StartsWithVariable.IsMatch(e)) { lines.Add(EntryLine(v, e, v.Expandable ? "undefined" : "not_expanded")); continue; }
                    if (!RootedPath.IsMatch(e)) continue;   // a relative PATH entry is the next check's
                    if (!Gone(e)) continue;
                    // "C:\tools\editor.exe --wait" is a command, not a path that went missing.
                    bool command = Enumerable.Range(0, e.Length).Any(i => e[i] == ' ' && File.Exists(e.Substring(0, i)));
                    if (!command) lines.Add(EntryLine(v, e, "missing"));
                }
            }
            if (lines.Count > 0) yield return EntriesFinding(L.T("health.env_missing.found", lines.Count), lines);
        }

        static bool HoldsPaths(EnvVar v, List<string> entries)
        {
            return v.IsPath || (entries.Count > 0 && entries.All(e => RootedPath.IsMatch(e) || StartsWithVariable.IsMatch(e)));
        }

        // ---- Entries listed twice ----

        /// <summary>One entry of a list variable, exactly as stored, and the folder it stands for.</summary>
        sealed class Segment
        {
            public EnvVar Var;
            public int Index;        // its place among the value's ';'-separated pieces
            public string Raw;
            public string Folder;    // null when it isn't a full path
            public Segment SameAs;   // the copy of the same folder that stays; null for one that stays itself
            public Segment Blocker;  // what stands between the two, when that keeps this copy from being removed
        }

        /// <summary>The folder an entry stands for, so "%SystemRoot%\system32" and "C:\WINDOWS\System32\" count as the same one.</summary>
        internal static string FolderOf(string raw, bool expandable)
        {
            string e = (expandable ? Environment.ExpandEnvironmentVariables(raw) : raw).Trim().Trim('"').Trim().TrimEnd('\\', '/');
            return RootedPath.IsMatch(e + "\\") ? e.Replace('/', '\\').ToUpperInvariant() : null;
        }

        /// <summary>
        /// The same folder more than once in a list of folders. Harmless, so the finding stays OK; the extra copies
        /// can be removed. The user's PATH is searched after the machine's, as one list.
        /// </summary>
        static IEnumerable<HealthFinding> EnvironmentDuplicates()
        {
            string profiles = (Path.GetDirectoryName(Env.UserProfile) ?? "").TrimEnd('\\').ToUpperInvariant() + "\\";
            var path = new List<Segment>();
            var lists = new List<List<Segment>> { path };
            foreach (var v in ReadEnvironment(false))   // machine first
            {
                if (!HoldsPaths(v, Entries(v.Value))) continue;
                var pieces = v.Raw.Split(';');
                var segments = Enumerable.Range(0, pieces.Length)
                    .Select(i => new Segment { Var = v, Index = i, Raw = pieces[i], Folder = FolderOf(pieces[i], v.Expandable) })
                    .Where(s => s.Folder != null).ToList();
                // A personal folder in the machine's PATH shouldn't be there (the other check reports it), so it is never the
                // copy to keep: it counts as a folder of its own, which still has its place in the order.
                if (v.IsPath && v.Machine && profiles.Length > 3)
                    foreach (var s in segments.Where(s => s.Folder.StartsWith(profiles, StringComparison.Ordinal))) s.Folder += "|" + s.Index;
                if (v.IsPath) path.AddRange(segments);
                else lists.Add(segments);
            }

            var action = new HealthAction { Kind = HealthActionKind.RemovePathEntries, Label = "remove_duplicates" };
            foreach (var list in lists)
            {
                MarkCopies(list);
                foreach (var s in list.Where(s => s.SameAs != null))
                {
                    action.PathEntries.Add(new PathEntry { Hive = s.Var.Machine ? RegistryHive.LocalMachine : RegistryHive.CurrentUser, Name = s.Var.Name, Index = s.Index, Raw = s.Raw, ValueAtScan = s.Var.Raw });
                    string same = s.Blocker != null ? L.T("health.env_duplicate.blocked", s.SameAs.Raw.Trim(), s.Blocker.Raw.Trim())
                                : s.SameAs.Var == s.Var ? L.T("health.env_duplicate.same", s.SameAs.Raw.Trim())
                                : L.T("health.env_duplicate.same_in", s.SameAs.Raw.Trim(), s.SameAs.Var.Scope);
                    // A quoted entry may hold a ';' of its own, and then the pieces aren't the entries: left for the user to edit.
                    action.Parts.Add(new HealthPart { Name = s.Raw.Trim(), Info = L.T("health.env.entry", same, s.Var.Name, s.Var.Scope), CanAct = s.Blocker == null && !s.Var.Raw.Contains("\"") });
                }
            }
            if (action.Parts.Count == 0) yield break;
            if (!action.Parts.Any(p => p.CanAct))
            {
                // Nothing here can be removed for the user, so the button leads to where they can do it themselves.
                var dialog = EnvironmentDialog(action.PathEntries.Any(e => e.Hive == RegistryHive.LocalMachine));
                dialog.Parts.AddRange(action.Parts);
                action = dialog;
            }
            var f = new HealthFinding { Status = HealthStatus.Ok, Found = L.T("health.env_duplicate.found", action.Parts.Count), Action = action };
            f.Details.AddRange(lists.SelectMany(l => l).Where(s => s.SameAs != null).SelectMany(s => new[] { s.Var.KeyLine, s.SameAs.Var.KeyLine }).Distinct());
            yield return f;
        }

        /// <summary>
        /// Decides which copy of each folder stays. Normally the first: taking a later one out changes nothing about
        /// what is found first. The exception is a copy written out in full ahead of one written with a variable
        /// (%SystemRoot%\system32): the one with the variable is the original, so that one stays and the other goes.
        /// That moves the folder down the list, so it is only done when no other folder sits between the two; when
        /// one does, neither copy is offered for removal, rather than removing the original.
        /// </summary>
        static void MarkCopies(List<Segment> list)
        {
            var order = new List<string>();
            var first = new Dictionary<string, Segment>();
            foreach (var s in list)
                if (!first.ContainsKey(s.Folder)) { first[s.Folder] = s; order.Add(s.Folder); }

            var originals = new Dictionary<string, Segment>();   // folder → its copy with a variable, when the first copy has none
            foreach (var f in first.Values)
            {
                if (f.Raw.Contains("%")) continue;
                var original = list.FirstOrDefault(s => s.Folder == f.Folder && s.Var == f.Var && s.Raw.Contains("%"));
                if (original != null) originals[f.Folder] = original;
            }
            var moved = new Dictionary<string, Segment>(originals);
            for (bool again = true; again; )
            {
                again = false;
                foreach (var folder in moved.Keys.ToList())
                {
                    int from = list.IndexOf(first[folder]), to = list.IndexOf(moved[folder]);
                    var between = list.Skip(from + 1).Take(to - from - 1).FirstOrDefault(s => first[s.Folder] == s && !moved.ContainsKey(s.Folder));
                    if (between == null) continue;
                    first[folder].Blocker = between;
                    moved.Remove(folder);
                    again = true;
                }
            }
            // Whatever the above let through, every folder must still be met in the order it was.
            Func<Segment, bool> stays = s => (moved.ContainsKey(s.Folder) ? moved[s.Folder] : first[s.Folder]) == s;
            if (!list.Where(stays).Select(s => s.Folder).SequenceEqual(order))
            {
                foreach (var folder in moved.Keys) first[folder].Blocker = moved[folder];
                moved.Clear();
            }

            foreach (var s in list)
            {
                Segment original;
                bool held = originals.TryGetValue(s.Folder, out original) && !moved.ContainsKey(s.Folder);   // its original couldn't be the one kept
                if (held && s == first[s.Folder]) s.SameAs = original;   // shown, with what is in the way
                else if (held && s == original) continue;                // Windows' own copy is never the one to go
                else if (!stays(s)) s.SameAs = moved.ContainsKey(s.Folder) ? moved[s.Folder] : first[s.Folder];
            }
        }

        // ---- Variables that change what runs ----

        const string JavaAgent = @"(?:^|\s)-(?:javaagent|agentpath|agentlib):(""[^""]+""|[^\s=]+)";

        /// <summary>Option variables, and the switch in each that makes the runtime load something. Without it, it loads nothing.</summary>
        static readonly Dictionary<string, string> LoadSwitches = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "JAVA_TOOL_OPTIONS", JavaAgent }, { "_JAVA_OPTIONS", JavaAgent }, { "JDK_JAVA_OPTIONS", JavaAgent },
            { "NODE_OPTIONS", @"(?:^|\s)(?:--require|-r|--import|--loader|--experimental-loader)[=\s]+(""[^""]+""|\S+)" },
            { "RUBYOPT", @"(?:^|\s)-r\s*(\S+)" },
            { "PERL5OPT", @"(?:^|\s)-[mM]\s*(\S+)" },
        };

        /// <summary>Variables whose whole value is the file (or files) a runtime loads when it starts.</summary>
        static readonly HashSet<string> LoadedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "DOTNET_STARTUP_HOOKS", "PYTHONSTARTUP" };

        /// <summary>The class id of a profiler DLL that every .NET program loads, once the matching switch is on.</summary>
        static readonly HashSet<string> Profilers = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "COR_PROFILER", "CORECLR_PROFILER" };

        const string LogonScript = "UserInitMprLogonScript";

        /// <summary>
        /// What Windows itself says these are. It never stores them per account, so a different value there is
        /// someone redirecting programs (elevated ones included) to another folder.
        /// </summary>
        static Dictionary<string, string> SystemValues()
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "windir", Env.Windows }, { "SystemRoot", Env.Windows }, { "SystemDrive", Path.GetPathRoot(Env.Windows) },
                { "ProgramFiles", Env.ProgramFiles }, { "ProgramW6432", Env.ProgramFiles }, { "ProgramFiles(x86)", Env.ProgramFilesX86 },
                { "ProgramData", Env.ProgramData }, { "ALLUSERSPROFILE", Env.ProgramData },
                { "ComSpec", Path.Combine(Environment.SystemDirectory, "cmd.exe") },
                { "USERPROFILE", Env.UserProfile }, { "APPDATA", Env.Roaming }, { "LOCALAPPDATA", Env.Local },
            };
        }

        static bool SamePath(string a, string b)
        {
            return string.Equals((a ?? "").Trim().Trim('"').TrimEnd('\\', '/'), (b ?? "").TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
        }

        static IEnumerable<HealthFinding> EnvironmentCode()
        {
            foreach (var f in CodeFindings())
            {
                var v = (EnvVar)f.Source;
                // A service's own variables aren't in that dialog.
                if (f.Action == null && f.Status != HealthStatus.Ok && v.Service == null) f.Action = EnvironmentDialog(v.Machine);
                yield return f.Finding;
            }
        }

        sealed class CodeFound { public HealthFinding Finding; public object Source; public HealthAction Action { get { return Finding.Action; } set { Finding.Action = value; } } public HealthStatus Status { get { return Finding.Status; } } }

        static IEnumerable<CodeFound> CodeFindings()
        {
            var vars = ReadEnvironment(true);
            var system = SystemValues();
            foreach (var v in vars)
            {
                string real, pattern;
                if (v.Service == null && system.TryGetValue(v.Name, out real))
                {
                    if (SamePath(v.Value, real)) continue;
                    var f = CodeFinding(v, L.T("health.env_code.replaces", v.Value), null, HealthStatus.Attention, "system");
                    f.Details.Add(L.T("health.env_code.real", real));
                    yield return new CodeFound { Finding = f, Source = v };
                }
                else if (v.Name.Equals(LogonScript, StringComparison.OrdinalIgnoreCase))
                {
                    yield return new CodeFound { Finding = CodeFinding(v, L.T("health.env_code.runs", v.Value), Env.ExecutableFromCommand(v.Value), HealthStatus.Attention, "logon"), Source = v };
                }
                else if (Profilers.Contains(v.Name))
                {
                    string file = ProfilerFile(vars, v);
                    var f = CodeFinding(v, L.T("health.env_code.loads", file ?? v.Value), file, HealthStatus.Note, null);
                    string switchName = v.Name.Replace("_PROFILER", "_ENABLE_PROFILING");
                    bool on = vars.Any(o => o.Name.Equals(switchName, StringComparison.OrdinalIgnoreCase) && o.Value.Trim() == "1" && (o.Service == null || o.Service == v.Service));
                    if (!on)
                    {
                        f.Status = HealthStatus.Ok;
                        f.Details.Add(L.T("health.env_code.off", switchName));
                        f.Advice = L.T("health.env_code.off.next");
                    }
                    yield return new CodeFound { Finding = f, Source = v };
                }
                else if (LoadedFiles.Contains(v.Name))
                {
                    foreach (var file in Entries(v.Value))
                        yield return new CodeFound { Finding = CodeFinding(v, L.T("health.env_code.loads", file), file, HealthStatus.Note, null), Source = v };
                }
                else if (LoadSwitches.TryGetValue(v.Name, out pattern))
                {
                    foreach (Match m in Regex.Matches(v.Value, pattern))
                    {
                        string loaded = m.Groups[1].Value.Trim('"');
                        yield return new CodeFound { Finding = CodeFinding(v, L.T("health.env_code.loads", loaded), loaded, HealthStatus.Note, null), Source = v };
                    }
                }
            }
        }

        /// <summary>One variable's finding. A file inside an installed program's folder explains itself: that program set it.</summary>
        static HealthFinding CodeFinding(EnvVar v, string found, string file, HealthStatus status, string advice)
        {
            var f = new HealthFinding { Subject = v.Name, Status = status, Found = found };
            if (advice != null) f.Advice = L.T("health.env_code." + advice + ".next");
            f.Details.Add(L.T("health.env.where", v.Where));
            f.Details.Add(L.T("health.env.value", v.Raw));
            if (string.IsNullOrEmpty(file) || !RootedPath.IsMatch(file)) return f;
            if (Gone(file)) f.Details.Add(L.T("health.env_code.file_missing"));
            else if (OfferOwner(f, file))
            {
                f.Status = HealthStatus.Ok;
                f.Advice = L.T("health.env_code.owned.next");
            }
            return f;
        }

        /// <summary>The profiler's DLL: named by a companion variable, or else registered under its class id.</summary>
        static string ProfilerFile(List<EnvVar> vars, EnvVar profiler)
        {
            foreach (var suffix in new[] { "_PATH_64", "_PATH", "_PATH_32" })
            {
                var path = vars.FirstOrDefault(o => o.Name.Equals(profiler.Name + suffix, StringComparison.OrdinalIgnoreCase) && o.Machine == profiler.Machine && o.Service == profiler.Service);
                if (path != null) return path.Value.Trim().Trim('"');
            }
            try
            {
                using (var server = Registry.ClassesRoot.OpenSubKey(@"CLSID\" + profiler.Value.Trim() + @"\InprocServer32"))
                {
                    string dll = server == null ? null : server.GetValue("") as string;
                    return string.IsNullOrWhiteSpace(dll) ? null : Environment.ExpandEnvironmentVariables(dll).Trim('"');
                }
            }
            catch (Exception) { return null; }
        }

        // ---- Search folders that are open to anyone ----

        // Everyone, Authenticated Users, the Users group, and whoever is signed in at the keyboard.
        static readonly HashSet<string> AnyAccount = new HashSet<string> { "S-1-1-0", "S-1-5-11", "S-1-5-32-545", "S-1-5-4" };
        const int GenericAll = 0x10000000, GenericWrite = 0x40000000;

        /// <summary>Whether the folder's own permissions give every account one of these rights. Unreadable permissions count as no.</summary>
        static bool AnyAccountCan(string dir, FileSystemRights rights)
        {
            try
            {
                var rules = new DirectoryInfo(dir).GetAccessControl(AccessControlSections.Access).GetAccessRules(true, true, typeof(SecurityIdentifier));
                foreach (FileSystemAccessRule rule in rules)
                {
                    if (rule.AccessControlType != AccessControlType.Allow) continue;
                    if ((rule.PropagationFlags & PropagationFlags.InheritOnly) != 0) continue;   // about what is inside, not the folder itself
                    if (!AnyAccount.Contains(rule.IdentityReference.Value)) continue;
                    if (((int)rule.FileSystemRights & ((int)rights | GenericAll | GenericWrite)) != 0) return true;
                }
            }
            catch (Exception) { }
            return false;
        }

        /// <summary>
        /// The machine-wide PATH is searched by every program, services and elevated ones included. A folder in it
        /// that any account can write to (or one that is missing and any account can create, or one inside somebody's
        /// profile) lets a program without rights leave a file for one with rights to run. A relative entry means a
        /// different folder for each program, in either PATH.
        /// </summary>
        static IEnumerable<HealthFinding> WritableSearchFolders()
        {
            const FileSystemRights AddFiles = FileSystemRights.WriteData | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
            string profiles = (Path.GetDirectoryName(Env.UserProfile) ?? "").TrimEnd('\\') + "\\";
            var lines = new List<HealthPart>();
            foreach (var v in ReadEnvironment(false).Where(v => v.IsPath))
            {
                foreach (var e in Entries(v.Value).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (StartsWithVariable.IsMatch(e)) continue;   // reported as an entry that leads nowhere
                    if (!RootedPath.IsMatch(e))
                    {
                        if (!e.StartsWith(@"\\")) lines.Add(EntryLine(v, e, "relative"));
                        continue;
                    }
                    if (!v.Machine || !OnFixedDrive(e)) continue;
                    if (profiles.Length > 3 && e.StartsWith(profiles, StringComparison.OrdinalIgnoreCase)) { lines.Add(EntryLine(v, e, "personal")); continue; }
                    if (Directory.Exists(e))
                    {
                        if (AnyAccountCan(e, AddFiles)) lines.Add(EntryLine(v, e, "writable"));
                        continue;
                    }
                    // Whoever creates a missing folder owns it, so what matters is who may create it.
                    string parent = Path.GetDirectoryName(e.TrimEnd('\\', '/'));
                    while (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent)) parent = Path.GetDirectoryName(parent);
                    if (!string.IsNullOrEmpty(parent) && AnyAccountCan(parent, AddFiles | FileSystemRights.AppendData)) lines.Add(EntryLine(v, e, "creatable"));
                }
            }
            if (lines.Count > 0) yield return EntriesFinding(L.T("health.path_writable.found", lines.Count), lines);
        }
    }
}
