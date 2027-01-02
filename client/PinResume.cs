using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace SpaceDrive
{
    internal sealed partial class OfflineStore
    {
        private readonly Dictionary<string,long> partials = new Dictionary<string,long>(StringComparer.Ordinal);
        private long partialBytes;

        private static string PinKey(params string[] values)
        {
            using (var sha = SHA256.Create())
            using (var data = new MemoryStream())
            using (var writer = new BinaryWriter(data))
            {
                foreach (string value in values) writer.Write(value ?? "");
                writer.Flush();
                return BitConverter.ToString(sha.ComputeHash(data.ToArray()), 0, 12).Replace("-", "").ToLowerInvariant();
            }
        }

        private string PinPrefix(PinCopy pin)
        {
            FolderQuota f = pin.Folder;
            return "pin-" + PinKey(home, pin.Path, f.id, f.name, f.workspaceId, f.workspaceName, f.kind, f.personalUser);
        }

        private static bool CanResume(Entry e)
        {
            string tag = e.ETag;
            return e.Size > PinBlocks.Block && tag != null && tag.Length > 2 && tag[0] == '"' &&
                   tag[tag.Length-1] == '"' && tag.IndexOfAny(new[] {'\r','\n','\0'}) < 0;
        }

        private void ForgetPart(string key, bool remove)
        {
            long length;
            if (partials.TryGetValue(key, out length))
            {
                partialBytes -= length;
                partials.Remove(key);
            }
            if (!remove) return;
            string stem = Path.Combine(root, key);
            Remove(stem + ".part");
            Remove(stem + ".map");
            Remove(stem + ".ready");
        }

        private void RememberPart(string key)
        {
            string stem = Path.Combine(root, key);
            string part = stem + ".part", map = stem + ".map";
            if (File.Exists(part) && File.Exists(map) && Regular(part) && Regular(map))
            {
                long n = new FileInfo(part).Length;
                if (n > 0 && n <= state.Limit * GiB - used - partialBytes)
                {
                    partials.Add(key, n);
                    partialBytes += n;
                    return;
                }
            }
            ForgetPart(key, true);
        }

        private void LoadParts()
        {
            HashSet<string> live = null;
            foreach (string path in Directory.EnumerateFiles(root, "pin-*"))
            {
                string key = Path.GetFileNameWithoutExtension(path);
                if (key.Length != 52 || !key.StartsWith("pin-", StringComparison.Ordinal) ||
                    key.Skip(4).Any(c => !Uri.IsHexDigit(c))) continue;
                switch (Path.GetExtension(path))
                {
                    case ".part":
                        if (live == null) live = new HashSet<string>(state.Copies.Select(PinPrefix), StringComparer.Ordinal);
                        if (live.Contains(key.Substring(0, 28))) RememberPart(key);
                        else ForgetPart(key, true);
                        break;
                    case ".map":
                        if (!File.Exists(Path.Combine(root, key + ".part"))) Remove(path);
                        break;
                    case ".ready": Remove(path); break;
                }
            }
            if (partialBytes > 0) TrimPages(state.Limit * GiB - used - partialBytes);
        }

        private void DropParts(PinCopy pin)
        {
            if (partials.Count == 0) return;
            string prefix = PinPrefix(pin);
            foreach (string key in partials.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray())
                ForgetPart(key, true);
        }
    }
}
