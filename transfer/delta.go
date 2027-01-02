package transfer

import (
	"bytes"
	"context"
	"encoding/binary"
	"fmt"
	"io"
	"net/http"
	"os"
)

// The index is an optional 64 KiB direct-mapped cache for one .part file.
// Its contents are never authoritative: appendChunk checks the entire SHA-256
// before committing any referenced range, even after a crash or a collision.
func blockSlot(sum []byte) int64 {
	return int64(binary.LittleEndian.Uint16(sum[8:])%4096) * 16
}

func (s *store) rememberBlock(id string, sum []byte, off int64) {
	f, err := os.OpenFile(s.file(id, ".blocks"), os.O_CREATE|os.O_WRONLY, 0600)
	if err != nil {
		return
	}
	defer f.Close()
	var record [16]byte
	copy(record[:8], sum)
	binary.LittleEndian.PutUint64(record[8:], uint64(off+1))
	_, _ = f.WriteAt(record[:], blockSlot(sum))
}

func (s *store) findBlock(v receipt, n int64, sum []byte) (int64, bool) {
	if v.Offset < n {
		return 0, false
	}
	f, err := os.Open(s.file(v.ID, ".blocks"))
	if err != nil {
		return 0, false
	}
	defer f.Close()
	var record [16]byte
	if _, err := f.ReadAt(record[:], blockSlot(sum)); err != nil || !bytes.Equal(record[:8], sum[:8]) {
		return 0, false
	}
	off := int64(binary.LittleEndian.Uint64(record[8:])) - 1
	return off, off >= 0 && off <= v.Offset-n
}

// A source can only be this upload's durable prefix or the same path under
// the caller's DAV credentials. A miss simply asks the client for the bytes.
func (g *gateway) deltaSource(ctx context.Context, auth string, v receipt, f *os.File, off, n int64, sum []byte) (io.ReadCloser, int) {
	if at, ok := g.store.findBlock(v, n, sum); ok {
		return io.NopCloser(io.NewSectionReader(f, at, n)), 200
	}
	if !v.Overwrite || off+n > v.OldSize {
		return nil, 204
	}
	if code := g.allowed(v.User, v.Path, 0, false); code != 200 {
		return nil, code
	}
	req := g.davRequest(ctx, http.MethodGet, v.Path, auth, nil)
	span := fmt.Sprintf("%d-%d", off, off+n-1)
	req.Header.Set("Range", "bytes="+span)
	res, err := g.http.Do(req)
	if err != nil {
		return nil, 204
	}
	full := res.StatusCode == 200 && off == 0 && n == v.OldSize
	partial := res.StatusCode == 206 && res.Header.Get("Content-Range") == fmt.Sprintf("bytes %s/%d", span, v.OldSize)
	if (full || partial) && res.ContentLength == n {
		return res.Body, 200
	}
	res.Body.Close()
	switch res.StatusCode {
	case 401, 403, 429:
		return nil, res.StatusCode
	default:
		return nil, 204
	}
}

var zeroPage [32 << 10]byte

type sparsePart struct{ file *os.File }

func (w sparsePart) Write(p []byte) (int, error) {
	if len(p) >= 4096 && len(p) <= len(zeroPage) && bytes.Equal(p, zeroPage[:len(p)]) {
		if _, err := w.file.Seek(int64(len(p)), io.SeekCurrent); err != nil {
			return 0, err
		}
		return len(p), nil
	}
	return w.file.Write(p)
}
