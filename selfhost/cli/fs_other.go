//go:build !linux

package main

import (
	"errors"
	"os"
)

func owned(os.FileInfo) bool      { return false }
func lock(string) (func(), error) { return nil, errors.New("requires Linux") }
func checkSpace(string) error     { return errors.New("requires Linux") }
