using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace SpaceDrive
{
    internal enum PortableConflict { Skip, Rename, Replace }

    internal sealed class PortablePlan
    {
        internal int Files, Folders, Conflicts, Skipped;
        internal long Bytes, AvailableBytes = -1;
        internal bool CanRun;
        internal string[] Warnings;
        internal string Source, Destination, Remote, Journal;
        internal bool Import, Zip;
        internal long ZipSize = -1, ZipDate;
        internal PortableConflict Conflict;
        internal readonly List<PortableItem> Items = new List<PortableItem>();
    }

    internal sealed class PortableItem
    {
        internal string Name, Target, Tag;
        internal bool Directory;
        internal long Size, Date, OldSize = -1, OldDate;
        internal PortableRecord Previous;
    }

    internal sealed class PortableProgress
    {
        internal int Completed, Total;
        internal long Bytes, TotalBytes;
        internal string Current;
    }

    internal sealed class PortableResult
    {
        internal int Completed, Skipped, Failed;
        internal string Manifest = "";
        internal string[] Errors = new string[0];
    }

    internal static partial class PortableTransfer
    {
        private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
        private static readonly char[] Invalid = Path.GetInvalidFileNameChars();

        private static string Canonical(string path)
        {
            if (String.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path) ||
                path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
                throw new ArgumentException(Lang.T("Выберите полный путь.", "Choose an absolute path."));
            string full = Path.GetFullPath(path);
            return full.Length == Path.GetPathRoot(full).Length ? full : full.TrimEnd('\\');
        }

        private static bool Within(string root, string path)
        {
            return Names.Equals(root, path) ||
                path.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
        }

        private static void CheckPath(string path)
        {
            for (var item = new DirectoryInfo(path); item != null; item = item.Parent)
                if ((File.GetAttributes(item.FullName) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException(Lang.T("Ссылки и точки подключения пропускаются.", "Links and junctions are excluded."));
        }

        private static bool ValidName(string name)
        {
            if (name.Length == 0 || name.IndexOfAny(Invalid) != -1 || name.EndsWith(".") || name.EndsWith(" ") ||
                Encoding.UTF8.GetByteCount(name) > 255) return false;
            string stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
            return stem != "NUL" && stem != "CON" && stem != "AUX" && stem != "PRN" &&
                   !(stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) &&
                     "0123456789¹²³".IndexOf(stem[3]) >= 0);
        }

        private static string Unique(string name, Func<string, bool> used)
        {
            string ext = Path.GetExtension(name), stem = name.Substring(0, name.Length - ext.Length);
            for (int i = 2; i < 100000; ++i)
            {
                string next = stem + " (" + i + ")" + ext;
                if (!used(next)) return next;
            }
            throw new IOException(Lang.T("Не удалось подобрать имя.", "Could not choose an available name."));
        }

        internal static PortablePlan Preview(string source, string destination, bool import, bool zip,
            PortableConflict conflict, CancellationToken token, Dav dav = null, string remotePath = null, string scope = null)
        {
            token.ThrowIfCancellationRequested();
            string src = Canonical(source), dst = Canonical(destination);
            if ((zip && import) || Within(src, dst) || (!zip && Within(dst, src)))
                throw new IOException(Lang.T("Выберите две отдельные папки.", "Choose separate folders."));
            if (import && (dav == null || String.IsNullOrEmpty(remotePath) ||
                !remotePath.StartsWith("/") || remotePath.EndsWith("/")))
                throw new IOException(Lang.T("Выберите папку на диске Veldisk.", "Choose a folder on your Veldisk drive."));
            string privateRoot = Program.Root;
            if (Within(privateRoot,src) || Within(privateRoot,dst))
                throw new IOException(Lang.T("Выберите папку вне данных приложения.", "Choose a folder outside the app data directory."));
            string parent = zip ? Path.GetDirectoryName(dst) : dst;
            if (!Directory.Exists(src) || !Directory.Exists(parent))
                throw new DirectoryNotFoundException(Lang.T("Папка недоступна.", "Folder unavailable."));
            CheckPath(src);
            CheckPath(parent);
            var p = new PortablePlan { Source=src, Destination=dst, Remote=remotePath, Import=import,
                Zip=zip, Conflict=conflict, Journal=JournalPath(src,dst,remotePath,conflict,scope) };
            if (zip)
            {
                if (!ValidName(Path.GetFileName(dst)) || Directory.Exists(dst))
                    throw new IOException(Lang.T("Выберите имя ZIP-файла.", "Choose a ZIP filename."));
                if (File.Exists(dst))
                {
                    p.Conflicts++;
                    CheckPath(dst);
                    if (conflict == PortableConflict.Skip)
                    {
                        p.Warnings = new[]{ Lang.T("Архив с таким именем уже есть.", "An archive with this name exists.") };
                        p.Skipped++;
                        return p;
                    }
                    if (conflict == PortableConflict.Rename)
                        p.Destination = Path.Combine(parent, Unique(Path.GetFileName(dst), name =>
                            File.Exists(Path.Combine(parent, name)) || Directory.Exists(Path.Combine(parent, name))));
                    else
                    {
                        var old = new FileInfo(dst);
                        p.ZipDate = old.LastWriteTimeUtc.Ticks;
                        p.ZipSize = old.Length;
                    }
                }
            }
            try { p.AvailableBytes = new DriveInfo(Path.GetPathRoot(parent)).AvailableFreeSpace; }
            catch (Exception ex) { if (!Recoverable(ex)) throw; }
            var scan = new Scan(p, dav, token);
            scan.Walk("", true);
            long required = p.Bytes - scan.Resumed + (zip ? 65536L + 256L * p.Items.Count : 0L);
            p.CanRun = p.Items.Count > 0 && (p.AvailableBytes < 0 || required <= p.AvailableBytes);
            if (p.AvailableBytes >= 0 && required > p.AvailableBytes)
                scan.Messages.Insert(0, Lang.T("Недостаточно места.", "Insufficient free space."));
            p.Warnings = scan.Messages.ToArray();
            return p;
        }

        private static bool Recoverable(Exception ex)
        {
            return ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException ||
                ex is InvalidDataException || ex is NotSupportedException;
        }

        private sealed class Scan
        {
            internal readonly List<string> Messages = new List<string>();
            private readonly PortablePlan plan;
            private readonly Dav dav;
            private readonly CancellationToken token;
            private readonly Dictionary<string,PortableRecord> history;
            private int names;
            internal long Resumed;
            private readonly string privateRoot = Program.Root;

            internal Scan(PortablePlan p, Dav client, CancellationToken ct)
            {
                plan = p;
                dav = client;
                token = ct;
                history = ReadJournal(p);
            }

            private void Skip(string path, string why)
            {
                plan.Skipped++;
                if (Messages.Count < 10) Messages.Add(path + " · " + why);
            }

            internal void Walk(string relative, bool destinationExists)
            {
                token.ThrowIfCancellationRequested();
                if (relative.Split('\\').Length > 128)
                {
                    Skip(relative, Lang.T("Слишком много уровней вложенности.", "Too many directory levels."));
                    return;
                }
                string src = Path.Combine(plan.Source,relative);
                CheckPath(src);
                var children = new Dictionary<string,Entry>(Names);
                if (destinationExists && plan.Import)
                {
                    string url = relative.Length == 0 ? plan.Remote : RemotePath(plan,relative);
                    foreach (Entry e in dav.List(url))
                        children[Path.GetFileName(e.Path)] = e;
                }
                var seen = new HashSet<string>(Names);
                foreach (FileSystemInfo f in new DirectoryInfo(src).EnumerateFileSystemInfos())
                {
                    token.ThrowIfCancellationRequested();
                    string name = Path.Combine(relative,f.Name);
                    names += name.Length;
                    if (names > 12000000 || plan.Items.Count >= 100000)
                        throw new IOException(Lang.T("Слишком много объектов. Разделите перенос по папкам.",
                            "Too many items. Transfer smaller subfolders separately."));
                    if (Names.Equals(privateRoot, f.FullName) || !ValidName(f.Name) || name.Length > 4000 || f.FullName.Length >= 32760 || !seen.Add(f.Name) ||
                        (f.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        Skip(name, Lang.T("Недопустимое имя, ссылка или совпадение регистра.", "Invalid name, link or case collision."));
                        continue;
                    }
                    var item = new PortableItem { Name=name, Target=name, Date=f.LastWriteTimeUtc.Ticks, Directory=f is DirectoryInfo };
                    if (!item.Directory) item.Size = ((FileInfo)f).Length;
                    PortableRecord prior;
                    if (!plan.Zip && !item.Directory && history.TryGetValue(name,out prior) &&
                        prior.Date == item.Date && prior.Size == item.Size &&
                        ValidName(prior.Leaf) && (plan.Conflict == PortableConflict.Rename || Names.Equals(prior.Leaf,f.Name)))
                    {
                        item.Previous = prior;
                        item.Target = Path.Combine(relative,prior.Leaf);
                    }
                    string local = Path.Combine(plan.Destination,item.Target);
                    Entry existing = null;
                    bool duplicate = !plan.Zip && destinationExists &&
                        (plan.Import ? children.TryGetValue(Path.GetFileName(item.Target),out existing) :
                         File.Exists(local) || Directory.Exists(local));
                    if (duplicate && !plan.Import && (File.GetAttributes(local) & FileAttributes.ReparsePoint) != 0)
                    {
                        Skip(name, Lang.T("Ссылка в месте назначения.", "Destination is a link."));
                        continue;
                    }
                    if (duplicate)
                    {
                        bool directory = plan.Import ? existing.IsDir : Directory.Exists(local);
                        if (item.Directory != directory)
                        {
                            plan.Conflicts++;
                            Skip(name, Lang.T("Файл и папка с одним именем.", "File and directory name conflict."));
                            continue;
                        }
                        if (directory) item.OldSize=0;
                        else
                        {
                            if (item.Previous == null || String.IsNullOrEmpty(item.Previous.Digest))
                            {
                                plan.Conflicts++;
                                if (Messages.Count < 10) Messages.Add(name + " · " + Lang.T("Имя занято", "Name already in use"));
                                if (plan.Conflict == PortableConflict.Skip) {plan.Skipped++; continue;}
                                if (plan.Conflict == PortableConflict.Rename)
                                {
                                    string copy = Unique(f.Name, n => children.ContainsKey(n) || seen.Contains(n) ||
                                        File.Exists(Path.Combine(src,n)) || Directory.Exists(Path.Combine(src,n)) ||
                                        File.Exists(Path.Combine(plan.Destination,relative,n)) ||
                                        Directory.Exists(Path.Combine(plan.Destination,relative,n)));
                                    seen.Add(copy);
                                    item.Target = Path.Combine(relative,copy);
                                    item.Previous = null;
                                }
                                else if (plan.Import)
                                {
                                    if (String.IsNullOrEmpty(existing.ETag))
                                    {
                                        Skip(name,Lang.T("Сервер не подтвердил версию.", "Server returned no version."));
                                        continue;
                                    }
                                    item.Tag = existing.ETag;
                                    item.OldSize = existing.Size;
                                    Resumed += Math.Min(existing.Size,item.Size);
                                }
                                else
                                {
                                    var old = new FileInfo(local);
                                    item.OldSize = old.Length;
                                    item.OldDate = old.LastWriteTimeUtc.Ticks;
                                }
                            }
                        }
                    }
                    else if (item.Previous != null && item.Previous.Digest != null) item.Previous = null;
                    if (!ValidName(Path.GetFileName(item.Target)) ||
                        (!plan.Zip && Path.Combine(plan.Destination,item.Target).Length >= 32760) ||
                        (plan.Import && Encoding.UTF8.GetByteCount(RemotePath(plan,item.Target)) > 4096))
                    {
                        Skip(name, Lang.T("Слишком длинный путь.", "Path too long."));
                        continue;
                    }
                    plan.Items.Add(item);
                    if (item.Directory)
                    {
                        plan.Folders++;
                        Walk(name, duplicate);
                    }
                    else
                    {
                        if (item.Previous != null)
                        {
                            if (item.Previous.Digest != null)
                            {
                                Resumed += item.Size;
                                if (plan.Import) item.OldSize=item.Size;
                            }
                            else if (!plan.Import)
                            {
                                string file = Part(Path.Combine(plan.Destination,item.Target),item.Previous);
                                if (File.Exists(file)) Resumed += Math.Min(item.Size, new FileInfo(file).Length);
                            }
                        }
                        plan.Files++;
                        plan.Bytes = checked(plan.Bytes+item.Size);
                    }
                }
            }
        }

        private static string RemotePath(PortablePlan p,string relative)
        {
            return p.Remote + "/" + relative.Replace('\\','/');
        }
    }
}
