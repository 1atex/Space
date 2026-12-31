package main

import (
	"io"
	"log"
	"net/http"
	"os"
	"time"

	"space/transfer"
)

func main() {
	origin := os.Getenv("DAV_ORIGIN")
	if origin == "" {
		origin = "http://sftpgo:10080"
	}
	spool := os.Getenv("SPACE_SPOOL")
	if spool == "" {
		spool = "/var/lib/space/spool"
	}
	srv := &http.Server{Addr: ":8085", Handler: transfer.New(origin, spool, nil), ReadHeaderTimeout: 10 * time.Second,
		ReadTimeout: 10 * time.Minute, WriteTimeout: 12 * time.Minute, IdleTimeout: 60 * time.Second,
		MaxHeaderBytes: 16 << 10, ErrorLog: log.New(io.Discard, "", 0)}
	if err := srv.ListenAndServe(); err != nil {
		log.Fatal("transfer gateway stopped")
	}
}
