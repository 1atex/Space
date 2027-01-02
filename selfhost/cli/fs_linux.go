package main

import (
	"fmt"
	"os"
	"syscall"
)

func owned(f os.FileInfo) bool { return int(f.Sys().(*syscall.Stat_t).Uid) == os.Geteuid() }
func lock(dir string) (func(), error) {
	f, err := os.Open(dir)
	if err != nil {
		return nil, err
	}
	if err = syscall.Flock(int(f.Fd()), syscall.LOCK_EX|syscall.LOCK_NB); err != nil {
		f.Close()
		return nil, fmt.Errorf("cannot lock installation: %w", err)
	}
	return func() { f.Close() }, nil
}
func checkSpace(dir string) error {
	var st syscall.Statfs_t
	if err := syscall.Statfs(dir, &st); err != nil {
		return err
	}
	free := st.Bavail * uint64(st.Bsize)
	fmt.Printf("Free space on %s: %.1f GiB\n", dir, float64(free)/(1<<30))
	if free < 256<<20 {
		return fmt.Errorf("less than 256 MiB available in %s", dir)
	}
	return nil
}
