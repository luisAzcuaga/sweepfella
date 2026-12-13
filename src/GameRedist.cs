using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Sweepfella
{
    /// <summary>
    /// The installers games carry along: Visual C++, DirectX, .NET and the like, in a "_CommonRedist" or "Redist"
    /// folder inside each game. The launcher runs them once, the first time the game starts, and they stay for
    /// good. Only installer files are taken (.exe, .msi, .cab...), and a folder holding any program that isn't
    /// named like an installer is left alone: some games keep the game itself in a folder called "redist".
    /// </summary>
    static class GameRedist
    {
        sealed class Game
        {
            public string Root;
        }

        const int MaxDepth = 4;   // EA keeps them as deep as __Installer\vc\vc2015\redist

        static readonly HashSet<string> FolderNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "_CommonRedist", "CommonRedist", "Redist", "_Redist", "__Redist", "Redists", "Redistributable", "Redistributables",
            "DirectX", "DXRedist", "DXSETUP", "VCRedist", "vc_redist", "DotNet", "DotNetFX", "Prerequisites", "_Prerequisites", "Prereqs",
        };

        static readonly HashSet<string> InstallerExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".exe", ".msi", ".msu", ".msp", ".cab" };

        /// <summary>How installers are named, whoever makes them: vc_redist.x64.exe, DXSETUP.exe, UEPrereqSetup_x64.exe, oalinst.exe...</summary>
        static readonly Regex InstallerName = new Regex(@"setup|install|redist|prereq|runtime|dotnet|netfx|ndp\d|directx|dxweb|physx|oalinst|xnafx|msxml", RegexOptions.IgnoreCase);

        const string SharedBySteam = "Steamworks Shared";   // Steam's own copy, which it installs new games from

        public static bool AnyGames()
        {
            return Games().Any();
        }

        /// <summary>One entry per folder of installers, largest first.</summary>
        public static List<Entry> Items()
        {
            var list = new List<Entry>();
            foreach (var game in Games())
            {
                var root = new DirectoryInfo(game.Root);
                foreach (var folder in Find(root, 1))
                {
                    var files = InstallerFiles(folder);
                    if (files == null || files.Count == 0) continue;
                    string parent = root.Parent == null ? root.FullName : root.Parent.FullName;
                    list.Add(new Entry
                    {
                        Path = folder.FullName, Name = folder.FullName.Substring(parent.TrimEnd('\\').Length + 1), Location = parent,
                        Files = files.Count, Bytes = files.Sum(f => Length(f)),
                    });
                }
            }
            return list.OrderByDescending(e => e.Bytes).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>Deletes the installers in one of those folders, and the folders that end up empty.</summary>
        public static Result Clean(Entry e)
        {
            var r = new Result();
            var folder = new DirectoryInfo(e.Path);
            var files = folder.Exists ? InstallerFiles(folder) : null;   // looked at again: it may have changed since it was listed
            if (files == null) return r;
            foreach (var f in files)
            {
                try
                {
                    long length = f.Length;
                    if ((f.Attributes & FileAttributes.ReadOnly) != 0) f.Attributes &= ~FileAttributes.ReadOnly;
                    f.Delete();
                    r.Files++;
                    r.Bytes += length;
                }
                catch (IOException) { r.Failed++; }
                catch (UnauthorizedAccessException) { r.Failed++; }
            }
            RemoveEmpty(folder);
            return r;
        }

        /// <summary>The folders named like a set of redistributables, down to MaxDepth; nothing is looked for inside one.</summary>
        static IEnumerable<DirectoryInfo> Find(DirectoryInfo dir, int depth)
        {
            DirectoryInfo[] subs;
            try { subs = dir.GetDirectories(); }
            catch (IOException) { yield break; }
            catch (UnauthorizedAccessException) { yield break; }
            foreach (var sub in subs)
            {
                if (Env.IsReparsePoint(sub)) continue;   // never follow symlinks or junctions
                if (FolderNames.Contains(sub.Name)) yield return sub;
                else if (depth < MaxDepth)
                    foreach (var deeper in Find(sub, depth + 1)) yield return deeper;
            }
        }

        /// <summary>
        /// The installer files under a folder, or null if it isn't only a set of installers: it holds a program
        /// that isn't named like one, or something that couldn't be read.
        /// </summary>
        static List<FileInfo> InstallerFiles(DirectoryInfo folder)
        {
            var files = new List<FileInfo>();
            return Collect(folder, files) ? files : null;
        }

        static bool Collect(DirectoryInfo dir, List<FileInfo> files)
        {
            FileSystemInfo[] entries;
            try { entries = dir.GetFileSystemInfos(); }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            foreach (var entry in entries)
            {
                if (Env.IsReparsePoint(entry)) continue;
                var sub = entry as DirectoryInfo;
                if (sub != null)
                {
                    if (!Collect(sub, files)) return false;
                    continue;
                }
                if (!InstallerExtensions.Contains(entry.Extension)) continue;
                if (entry.Extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) && !InstallerName.IsMatch(entry.Name)) return false;
                files.Add((FileInfo)entry);
            }
            return true;
        }

        static void RemoveEmpty(DirectoryInfo dir)
        {
            try
            {
                foreach (var sub in dir.GetDirectories())
                    if (!Env.IsReparsePoint(sub)) RemoveEmpty(sub);
                dir.Delete(false);   // only if it ended up empty
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        static long Length(FileInfo f)
        {
            try { return f.Length; }
            catch (IOException) { return 0; }
        }

        // ---- Where each launcher says its games are ----

        static IEnumerable<Game> Games()
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var root in SteamGames().Concat(EpicGames()).Concat(BattleNetGames()).Concat(RegistryGames()))
            {
                if (string.IsNullOrWhiteSpace(root)) continue;
                string path;
                try { path = Env.Normalize(root); }
                catch (ArgumentException) { continue; }
                catch (NotSupportedException) { continue; }
                // A drive root or a path guard's folder is never a game, whatever a stale registry value says.
                if (path.TrimEnd('\\').Length <= 3 || !PathGuard.IsSafeToEmpty(path) || !Directory.Exists(path) || !seen.Add(path)) continue;
                yield return new Game { Root = path };
            }
        }

        /// <summary>
        /// Installed Steam games that have been played: Steam runs a game's installers the first time it starts,
        /// so one that was never started still needs them.
        /// </summary>
        static IEnumerable<string> SteamGames()
        {
            foreach (var common in UsageScanner.SteamLibraries())
            {
                string[] manifests;
                try { manifests = Directory.GetFiles(Path.GetDirectoryName(common), "appmanifest_*.acf"); }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }
                foreach (var manifest in manifests)
                {
                    string text;
                    try { text = File.ReadAllText(manifest); }
                    catch (IOException) { continue; }
                    catch (UnauthorizedAccessException) { continue; }
                    var dir = Regex.Match(text, @"""installdir""\s+""([^""]+)""");
                    var played = Regex.Match(text, @"""LastPlayed""\s+""(\d+)""");
                    if (!dir.Success || dir.Groups[1].Value.Equals(SharedBySteam, StringComparison.OrdinalIgnoreCase)) continue;
                    if (played.Success && played.Groups[1].Value.Trim('0').Length == 0) continue;   // never started
                    yield return Path.Combine(common, dir.Groups[1].Value.Replace(@"\\", @"\"));
                }
            }
        }

        /// <summary>Epic keeps one small JSON file per installed game, with its folder.</summary>
        static IEnumerable<string> EpicGames()
        {
            string dir = Env.Combine(Env.ProgramData, "Epic", "EpicGamesLauncher", "Data", "Manifests");
            if (dir == null || !Directory.Exists(dir)) yield break;
            string[] items;
            try { items = Directory.GetFiles(dir, "*.item"); }
            catch (IOException) { yield break; }
            catch (UnauthorizedAccessException) { yield break; }
            foreach (var item in items)
            {
                string text;
                try { text = File.ReadAllText(item); }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }
                var m = Regex.Match(text, @"""InstallLocation""\s*:\s*""((?:[^""\\]|\\.)*)""");
                if (m.Success) yield return m.Groups[1].Value.Replace(@"\\", @"\").Replace(@"\/", "/").Replace('/', '\\');
            }
        }

        /// <summary>
        /// Battle.net keeps its games in a binary file; their folders are in it as plain text ("C:/Games/Overwatch"),
        /// so anything in there that reads like a path and is a folder that exists is one.
        /// </summary>
        static IEnumerable<string> BattleNetGames()
        {
            string db = Env.Combine(Env.ProgramData, "Battle.net", "Agent", "product.db");
            if (db == null || !File.Exists(db)) yield break;
            string text;
            try { text = System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(db)); }
            catch (IOException) { yield break; }
            catch (UnauthorizedAccessException) { yield break; }
            foreach (Match m in Regex.Matches(text, @"[A-Za-z]:[/\\][^\x00-\x1F\uFFFD""<>|?*]+"))
            {
                string path = m.Value.Replace('/', '\\').TrimEnd('\\', ' ');
                if (Directory.Exists(path)) yield return path;
            }
        }

        /// <summary>GOG, EA (and Origin before it) and Ubisoft Connect record each game's folder in the registry.</summary>
        static IEnumerable<string> RegistryGames()
        {
            var places = new[]
            {
                new[] { @"SOFTWARE\GOG.com\Games", "path" },
                new[] { @"SOFTWARE\Electronic Arts", "Install Dir" },
                new[] { @"SOFTWARE\EA Games", "Install Dir" },
                new[] { @"SOFTWARE\Ubisoft\Launcher\Installs", "InstallDir" },
            };
            foreach (var view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
                foreach (var place in places)
                {
                    var found = new List<string>();
                    try
                    {
                        using (var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view))
                        using (var games = baseKey.OpenSubKey(place[0]))
                        {
                            if (games == null) continue;
                            foreach (var name in games.GetSubKeyNames())
                                using (var game = games.OpenSubKey(name))
                                {
                                    string path = game == null ? null : game.GetValue(place[1]) as string;
                                    if (path != null) found.Add(path.Replace('/', '\\'));
                                }
                        }
                    }
                    catch (System.Security.SecurityException) { }
                    catch (UnauthorizedAccessException) { }
                    catch (IOException) { }
                    foreach (var path in found) yield return path;
                }
        }
    }
}
