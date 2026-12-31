//go:build linux

package main

import (
	"fmt"
	"os"
	"syscall"
)

func systemHealth(v *healthReport, path string) {
	var fs syscall.Statfs_t
	if syscall.Statfs(path, &fs) == nil {
		v.Free = int64(fs.Bavail) * fs.Bsize
		v.Total = int64(fs.Blocks) * fs.Bsize
	}
	var ru syscall.Rusage
	if syscall.Getrusage(syscall.RUSAGE_SELF, &ru) == nil {
		v.CPU = (ru.Utime.Nano() + ru.Stime.Nano()) / 1000
	}
	if b, e := os.ReadFile("/proc/self/statm"); e == nil {
		var vm, rss int64
		if n, _ := fmt.Sscan(string(b), &vm, &rss); n == 2 {
			v.RSS = rss * int64(os.Getpagesize())
		}
	}
}
