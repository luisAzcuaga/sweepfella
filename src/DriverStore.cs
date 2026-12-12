using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Sweepfella
{
    /// <summary>
    /// Windows' driver store (System32\DriverStore\FileRepository): every driver package ever installed, each
    /// version in its own folder. Older versions of a driver only take space, so Cleanup offers to delete them.
    /// Deleting goes through pnputil, which refuses a package some device still uses.
    /// </summary>
    static class DriverStore
    {
        /// <summary>The versions of one driver that are older than its newest.</summary>
        public sealed class Family
        {
            public string Inf;                                           // "amdocl.inf"
            public readonly List<string> Older = new List<string>();     // store folders
            public long Bytes;
            public string Key { get { return "driver:" + Inf; } }
        }

        static string Repository { get { return Env.Combine(Env.Windows, "System32", "DriverStore", "FileRepository"); } }

        /// <summary>
        /// Which published name (oemNN.inf, what pnputil takes) each third-party store folder has. Windows keeps a
        /// copy of the package's INF as Windows\INF\oemNN.inf, so the two are matched by content. Packages that ship
        /// with Windows have no such name and are never offered.
        /// </summary>
        public static Dictionary<string, string> PublishedNames()
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var bySize = new Dictionary<long, List<string>>();
            foreach (var dir in Env.SubDirs(Repository))
            {
                int cut = Path.GetFileName(dir).IndexOf(".inf_", StringComparison.OrdinalIgnoreCase);
                if (cut <= 0) continue;
                string inf = Path.Combine(dir, Path.GetFileName(dir).Substring(0, cut + 4));
                try
                {
                    if (!File.Exists(inf)) continue;
                    long size = new FileInfo(inf).Length;
                    List<string> same;
                    if (!bySize.TryGetValue(size, out same)) bySize[size] = same = new List<string>();
                    same.Add(inf);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            string infDir = Env.Combine(Env.Windows, "INF");
            string[] published;
            try { published = Directory.GetFiles(infDir, "oem*.inf"); }
            catch (IOException) { return map; }
            catch (UnauthorizedAccessException) { return map; }
            foreach (var oem in published)
            {
                try
                {
                    List<string> candidates;
                    if (!bySize.TryGetValue(new FileInfo(oem).Length, out candidates)) continue;
                    byte[] content = File.ReadAllBytes(oem);
                    string match = candidates.FirstOrDefault(c => !map.ContainsKey(Path.GetDirectoryName(c)) && File.ReadAllBytes(c).SequenceEqual(content));
                    if (match != null) map[Path.GetDirectoryName(match)] = Path.GetFileName(oem);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return map;
        }

        /// <summary>Drivers with more than one version in the store, with everything but the newest of each, biggest first.</summary>
        public static List<Family> OldVersions()
        {
            var published = PublishedNames();
            var used = InUse();
            var found = new List<Family>();
            var groups = Env.SubDirs(Repository).Select(d => new DirectoryInfo(d))
                .Where(d => d.Name.IndexOf(".inf_", StringComparison.OrdinalIgnoreCase) > 0)
                .GroupBy(d => d.Name.Substring(0, d.Name.IndexOf(".inf_", StringComparison.OrdinalIgnoreCase) + 4), StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1);
            foreach (var g in groups)
            {
                var older = g.OrderByDescending(d => d.CreationTimeUtc).Skip(1)
                    .Where(d => published.ContainsKey(d.FullName) && !used.Contains(published[d.FullName])).ToList();
                if (older.Count == 0) continue;
                var family = new Family { Inf = g.Key.ToLowerInvariant(), Bytes = older.Sum(d => SizeOf(d)) };
                family.Older.AddRange(older.Select(d => d.FullName));
                found.Add(family);
            }
            return found.OrderByDescending(f => f.Bytes).ToList();
        }

        /// <summary>
        /// Published names of the packages some installed device runs on, as each device's driver key records
        /// (InfPath). "Older" goes by date, but the older package can be the one in use: a device may never have
        /// moved to the newer one, or two different packages share a file name. Windows wouldn't delete those anyway.
        /// </summary>
        static HashSet<string> InUse()
        {
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var classes = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class"))
            {
                if (classes == null) return used;
                foreach (var cls in classes.GetSubKeyNames())
                    try
                    {
                        using (var c = classes.OpenSubKey(cls))
                        {
                            if (c == null) continue;
                            foreach (var instance in c.GetSubKeyNames())
                                try
                                {
                                    using (var k = c.OpenSubKey(instance))
                                    {
                                        string inf = k == null ? null : k.GetValue("InfPath") as string;
                                        if (!string.IsNullOrEmpty(inf)) used.Add(inf);
                                    }
                                }
                                catch (System.Security.SecurityException) { }   // "Properties" keys are closed even to administrators
                                catch (UnauthorizedAccessException) { }
                        }
                    }
                    catch (System.Security.SecurityException) { }
                    catch (UnauthorizedAccessException) { }
            }
            return used;
        }

        // ---- As a Cleanup category ----

        public static List<Entry> Items()
        {
            return OldVersions().Select(f => new Entry
            {
                Path = f.Key, Name = f.Inf, Files = f.Older.Count, Bytes = f.Bytes,
                Location = L.T("cat.old_drivers.older", f.Older.Count),
                Summary = L.T("cat.old_drivers.entry", f.Inf, f.Older.Count, Bytes.Format(f.Bytes)),
            }).ToList();
        }

        /// <summary>Deletes a driver's older versions. Files = packages removed, Failed = kept because a device uses them.</summary>
        public static Result Clean(Entry entry)
        {
            var r = new Result();
            var family = OldVersions().FirstOrDefault(f => f.Key == entry.Path);
            if (family == null) return r;
            var published = PublishedNames();
            foreach (var folder in family.Older)
            {
                string inf, output;
                if (!published.TryGetValue(folder, out inf)) continue;
                long bytes = SizeOf(new DirectoryInfo(folder));
                HealthFixer.RunTool("pnputil.exe", "/delete-driver " + inf, out output);
                if (Directory.Exists(folder)) r.Failed++;
                else { r.Files++; r.Bytes += bytes; }
            }
            return r;
        }

        public static long SizeOf(DirectoryInfo dir)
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
