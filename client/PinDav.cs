using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Cryptography;

namespace SpaceDrive
{
    internal sealed partial class Dav
    {
        // Fetch each contiguous gap in one request. A resumed range must
        // belong to exactly the version from the directory listing.
        internal void DownloadPin(Entry e, string path, Action<long,long> report)
        {
            using (var blocks = PinBlocks.Open(e, path))
            using (var sha = SHA256.Create())
            {
                var buffer = new byte[64 << 10];
                report(blocks.CompletedBytes, e.Size);
                long i = 0;
                while (i < blocks.Count)
                {
                    if (blocks.Has(i)) { i++; continue; }
                    long next = i + 1;
                    while (next < blocks.Count && !blocks.Has(next)) ++next;
                    long start = i * PinBlocks.Block;
                    long end = Math.Min(next * PinBlocks.Block, e.Size) - 1;
                    var req = Request("GET", e.Path);
                    req.AddRange(start, end);
                    req.Headers[HttpRequestHeader.IfMatch] = e.ETag;
                    using (var response = Send(req, null, 200, 206))
                    {
                        string range = String.Format(CultureInfo.InvariantCulture,
                            "bytes {0}-{1}/{2}", start, end, e.Size);
                        if (response.Headers["ETag"] != e.ETag || response.ContentLength != end - start + 1 ||
                            (response.StatusCode == HttpStatusCode.OK
                                ? start != 0 || end != e.Size - 1 : response.Headers["Content-Range"] != range))
                            throw new InvalidDataException(Lang.T("Версия файла изменилась.", "File version changed."));
                        using (Stream input = response.GetResponseStream())
                        {
                            for (; i < next; ++i)
                            {
                                int left = (int)Math.Min(PinBlocks.Block, e.Size - i * PinBlocks.Block);
                                sha.Initialize();
                                using (Stream output = blocks.Begin(i))
                                {
                                    while (left > 0)
                                    {
                                        int n = TransferLimits.Download.Read(input, buffer, 0, Math.Min(buffer.Length, left));
                                        if (n <= 0) throw new EndOfStreamException();
                                        output.Write(buffer, 0, n);
                                        sha.TransformBlock(buffer, 0, n, null, 0);
                                        left -= n;
                                    }
                                }
                                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                                blocks.Commit(i, Convert.ToBase64String(sha.Hash));
                                report(blocks.CompletedBytes, e.Size);
                            }
                        }
                    }
                }
                blocks.Finish();
            }
        }
    }
}
