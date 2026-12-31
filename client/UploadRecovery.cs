using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace SpaceDrive
{
    internal static class UploadSparse
    {
        private const uint SetSparse = 0x900C4;
        private const uint SetZeroData = 0x980C8;

        [StructLayout(LayoutKind.Sequential)]
        private struct Region { public long Start, End; }

        [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
        private static extern bool Set(SafeFileHandle file, uint code, IntPtr input, int inSize,
                                       IntPtr output, int outSize, out uint used, IntPtr overlapped);

        [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
        private static extern bool Punch(SafeFileHandle file, uint code, ref Region input, int inSize,
                                         IntPtr output, int outSize, out uint used, IntPtr overlapped);

        internal static bool Enable(FileStream file)
        {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT) return false;
            uint used;
            return Set(file.SafeFileHandle, SetSparse, IntPtr.Zero, 0, IntPtr.Zero, 0, out used, IntPtr.Zero);
        }

        // Called only for an acknowledged prefix after the marker is durably replaced.
        internal static bool Release(FileStream file, long start, long end)
        {
            uint used;
            var region = new Region { Start = start, End = end };
            return Punch(file.SafeFileHandle, SetZeroData, ref region, 16, IntPtr.Zero, 0, out used, IntPtr.Zero);
        }
    }

    internal sealed partial class Storage
    {
        public string CachePath { get { return cache; } }

        private static string NewSession()
        {
            byte[] key = new byte[24];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(key);
            return BitConverter.ToString(key).Replace("-", "").ToLowerInvariant();
        }

        // One atomic marker contains both path and recovery information. Older clients
        // reject the new header instead of interpreting sparse ranges as original bytes.
        private static string StageHeader(Pending p)
        {
            if (p.Session == null && p.Released != 0) throw new InvalidDataException();
            // Older clients must not publish a guarded edit as an unconditional PUT.
            string guard=p.BaseTag==null?"":"@base,"+Convert.ToBase64String(Utf8.GetBytes(p.BaseTag))+"\n";
            if(p.Held || p.Priority!=0)guard="@plan,"+(p.Held?"1":"0")+","+(p.Priority+1).ToString(CultureInfo.InvariantCulture)+"\n"+guard;
            if(p.RootId!=null)guard="@root,"+p.RootId+"\n"+guard;
            if (p.Session == null && !p.Cancelling) return guard;
            return guard+"@2," + (p.Session ?? "-") + "," + p.Released.ToString(CultureInfo.InvariantCulture)
                + (p.Cancelling ? ",1\n" : ",0\n");
        }

        private static Pending RestoreStage(ref string marker)
        {
            var p = new Pending();
            if(marker.StartsWith("@root,",StringComparison.Ordinal)){
                int line=marker.IndexOf('\n');
                if(line<7 || line>69)throw new InvalidDataException();
                p.RootId=marker.Substring(6,line-6);
                if(!Regex.IsMatch(p.RootId,@"\A[a-z0-9][a-z0-9_-]{0,62}\z"))throw new InvalidDataException();
                marker=marker.Substring(line+1);
            }
            if(marker.StartsWith("@plan,",StringComparison.Ordinal)){
                if(marker.Length<11 || marker[7]!=',' || marker[9]!='\n' ||
                    (marker[6]!='0'&&marker[6]!='1') || marker[8]<'0'||marker[8]>'2')throw new InvalidDataException();
                p.Held=marker[6]=='1';p.Priority=(int)(marker[8]-'1');
                marker=marker.Substring(10);
            }
            if(marker.StartsWith("@base,",StringComparison.Ordinal)){
                int line=marker.IndexOf('\n');
                if(line<6||line>1030)throw new InvalidDataException();
                p.BaseTag=Utf8.GetString(Convert.FromBase64String(marker.Substring(6,line-6)));
                marker=marker.Substring(line+1);
            }
            if (!marker.StartsWith("@2,", StringComparison.Ordinal)) return p;
            int end = marker.IndexOf('\n');
            if (end < 0 || end > 90) throw new InvalidDataException();
            string[] fields = marker.Substring(0, end).Split(',');
            if (fields.Length != 4 || !Regex.IsMatch(fields[1], @"\A(?:[0-9a-f]{48}|-)\z") ||
                !Int64.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out p.Released) ||
                (fields[3] != "0" && fields[3] != "1")) throw new InvalidDataException();
            p.Cancelling = fields[3] == "1";
            p.Session = fields[1] == "-" ? null : fields[1];
            if (p.Session == null && p.Released != 0) throw new InvalidDataException();
            marker = marker.Substring(end + 1);
            return p;
        }

        // Only new, sequential files are eligible. A confirmed prefix always remains
        // readable through the private session until its final publication.
        private void Reclaim(Pending p)
        {
            const long retain = 8L << 20;
            const long step = 8L << 20;
            if (!p.Sparse || !p.Fresh || p.NonLinear || p.Rebuilding || p.Problem != null) return;
            long end = ((p.Confirmed - retain) / step) * step;
            long before = p.Released;
            if (end <= before) return;
            FileStream file = p.Stream ?? new FileStream(p.Data, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            try
            {
                file.Flush(true);
                if (end > file.Length) throw new IOException(Lang.T("Изменился размер локальной копии.", "Local copy size changed."));
                p.Released = end;
                try { Mark(p, p.Path, p.Fresh); }
                catch { p.Released = before; throw; }
                if (!UploadSparse.Release(file, before, end))
                {
                    // The marker is conservative. Even a failed ioctl cannot make this
                    // range readable from a potentially partially punched local file.
                    p.Sparse = p.Backpressure = false;
                }
            }
            finally { if (p.Stream == null) file.Dispose(); }
        }

        // Caller holds gate. A short read at the boundary lets the next read use the
        // local tail. Never read a hole if the server is offline or the session is lost.
        private int ReadReleased(Pending p, long offset, byte[] buffer, int count)
        {
            int take = (int)Math.Min(Math.Min((long)count, Chunk), p.Released - offset);
            string id = p.Session, path = p.Path;
            Monitor.Exit(gate);
            try { dav.ReadStage(id, path, offset, buffer, take); }
            finally { Monitor.Enter(gate); }
            return take;
        }

        // Restore the entire acknowledged prefix before editing previously sent bytes,
        // moving a pending upload or cancelling it. Failed restores keep the old marker.
        private void Materialize(Pending p)
        {
            if (p.Released == 0) return;
            byte[] bytes = new byte[Chunk];
            FileStream file = p.Stream ?? new FileStream(p.Data, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            try
            {
                for (long pos = 0; pos < p.Released;)
                {
                    Check();
                    int take = ReadReleased(p, pos, bytes, bytes.Length);
                    Check();
                    file.Position = pos;
                    file.Write(bytes, 0, take);
                    pos += take;
                }
                file.Flush(true);
                long before = p.Released;
                p.Released = 0;
                try { Mark(p, p.Path, p.Fresh); }
                catch { p.Released = before; throw; }
            }
            finally { if (p.Stream == null) file.Dispose(); }
        }

        private void DropStage(Pending p)
        {
            if (p.Session == null) return;
            Materialize(p);
            string id = p.Session;
            Monitor.Exit(gate);
            try { dav.CancelStage(id); }
            finally { Monitor.Enter(gate); }
            p.Session = null;
            p.Conflict=null;
            p.Linked = p.Finalizing = false;
            p.Submitted = p.Confirmed = 0;
            Mark(p, p.Path, p.Fresh);
        }

        private void ResetStage(Pending p)
        {
            p.Rebuilding = true;
            try
            {
                // Yield to a chunk already on the wire, but never block the dispatcher
                // indefinitely if the server is not responding.
                DateTime until = DateTime.UtcNow.AddSeconds(6);
                while (p.Uploading)
                {
                    if (DateTime.UtcNow >= until) throw new IOException(Lang.T("Дождитесь окончания передачи блока.", "Wait for the current block to finish."));
                    Monitor.Wait(gate, 200);
                    Check();
                }
                DropStage(p);
                p.TransferError = null;
            }
            finally { p.Rebuilding = false; wake.Set(); }
        }

        private void SaveCancelled(Pending p)
        {
            lock (gate)
            {
                if (p.Stream != null || p.Loading) throw new IOException(Lang.T("Закройте записываемый файл.", "Close the file being written."));
                p.Rebuilding = true;
                try
                {
                    try { DropStage(p); }
                    catch (DavException ex)
                    {
                        // Finish may have won the race with a persisted cancellation.
                        // Keep polling the original session, never issue a remote DELETE.
                        if (ex.Code != 409 || !p.Ready || p.Released != 0) throw;
                        p.Cancelling = false;
                        p.Linked = false;
                        Mark(p, p.Path, p.Fresh);
                        recovery = Lang.T("Сервер уже начал публиковать файл. Проверьте его на диске.", "Publishing has started. Check the file on the drive.");
                        return;
                    }
                    string dir = Path.Combine(cache, "Cancelled", Path.GetFileName(p.Id));
                    string leaf = Leaf(p.Path);
                    if (leaf.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new InvalidDataException();
                    Directory.CreateDirectory(dir);
                    File.Move(p.Data, Path.Combine(dir, leaf));
                    pending.Remove(p.Path);
                    Invalidate(p.Path);
                    File.Delete(p.Marker);
                }
                finally { p.Rebuilding = false; }
            }
        }
    }
}
