FROM --platform=$BUILDPLATFORM golang:1.26-alpine AS builder
WORKDIR /src/portal
ENV CGO_ENABLED=0
COPY portal/go.mod portal/go.sum ./
COPY transfer/go.mod /src/transfer/go.mod
RUN go mod download
COPY transfer/*.go /src/transfer/
COPY portal/*.go ./
COPY portal/static/ ./static/
ARG TARGETOS TARGETARCH
RUN --mount=type=cache,target=/root/.cache/go-build GOOS=${TARGETOS:-linux} GOARCH=${TARGETARCH:-amd64} go build -mod=readonly -trimpath -ldflags="-s -w" -o /space .
COPY LICENSE /licenses/Space/LICENSE
RUN set -eu; \
    cp "$(go env GOROOT)/LICENSE" /licenses/Go-LICENSE; \
    cp static/*-license.txt /licenses/; \
    go list -mod=readonly -deps -f '{{with .Module}}{{if and .Version (not .Replace)}}{{.Path}}@{{.Version}} {{.Dir}}{{end}}{{end}}' . > /tmp/modules; \
    sort -u /tmp/modules | while read -r module dir; do \
        [ -n "$module" ] || continue; \
        mkdir -p "/licenses/$module"; \
        cp "$dir"/LICENSE* "/licenses/$module/"; \
        if [ -f "$dir/NOTICE" ]; then cp "$dir/NOTICE" "/licenses/$module/"; fi; \
    done
FROM scratch
COPY --from=builder /space /space
COPY --from=builder /licenses /licenses
WORKDIR /policy
USER 65532:65532
ENTRYPOINT ["/space"]
