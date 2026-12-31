//go:build !linux

package main

// Production is Linux. Cross-platform tests still enforce the configured limit.
func enoughSpace(string, int64) bool { return true }
func syncArchiveDir(string) error    { return nil }
