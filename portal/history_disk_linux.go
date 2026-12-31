//go:build linux

package main

import (
	"os"
	"syscall"
)

func enoughSpace(dir string, n int64) bool {
	var s syscall.Statfs_t
	return syscall.Statfs(dir, &s) == nil && int64(s.Bavail)*int64(s.Bsize) >= (4<<30)+n
}
func syncArchiveDir(dir string) error {
	f, e := os.Open(dir)
	if e != nil {
		return e
	}
	defer f.Close()
	return f.Sync()
}
