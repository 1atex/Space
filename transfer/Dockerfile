FROM golang:1.26-alpine AS builder
WORKDIR /src
COPY go.mod *.go ./
COPY cmd/transfer ./cmd/transfer
RUN CGO_ENABLED=0 go build -trimpath -ldflags="-s -w" -o /transfer ./cmd/transfer && mkdir /spool
FROM scratch
COPY --from=builder /transfer /transfer
COPY --from=builder --chown=65532:65532 /spool /var/lib/space/spool
USER 65532:65532
ENTRYPOINT ["/transfer"]
