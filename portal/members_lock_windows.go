package main

import (
	"golang.org/x/sys/windows"
	"os"
)

// Interoperate with the CLI's msvcrt.locking at offset zero. Closing the
// handle releases the lock, including on abrupt process termination.
func memberLock(f *os.File) error {
	return windows.LockFileEx(windows.Handle(f.Fd()), windows.LOCKFILE_EXCLUSIVE_LOCK, 0, 1, 0, &windows.Overlapped{})
}
