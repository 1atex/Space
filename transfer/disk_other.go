//go:build !linux

package transfer

// Production storage is supported on Linux. Cross-platform development still
// enforces the configured spool limits and synchronizes every data/metadata file.
func available(string) int64     { return 1 << 62 }
func syncDirectory(string) error { return nil }
