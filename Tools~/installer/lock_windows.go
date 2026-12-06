package main

import (
	"os"
	"syscall"
	"unsafe"
)

func acquireLock(path string) (*os.File, error) {
	file, err := os.OpenFile(path, os.O_CREATE|os.O_RDWR, 0600)
	if err != nil {
		return nil, err
	}
	handleLock := syscall.NewLazyDLL("kernel32.dll").NewProc("LockFileEx")
	var offset syscall.Overlapped
	result, _, lockErr := handleLock.Call(file.Fd(), 3, 0, 1, 0, uintptr(unsafe.Pointer(&offset)))
	if result == 0 {
		_ = file.Close()
		return nil, lockErr
	}
	return file, nil
}
