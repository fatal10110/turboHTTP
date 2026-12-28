# The settings server (main.c, #704) on Debian bookworm's libnghttp2 (1.52.0) and OpenSSL, built and run on the
# pinned base image docker/nghttpd uses. nghttpd itself cannot change its SETTINGS while a connection is open.
FROM debian:bookworm-slim@sha256:99c0b25c46d0214d5a2091092e7908907dcaecd6a962cde0ac700acee222b6f3 AS build
RUN apt-get update \
 && apt-get install -y --no-install-recommends gcc libc6-dev libnghttp2-dev libssl-dev \
 && rm -rf /var/lib/apt/lists/*
COPY main.c /src/
RUN gcc -std=gnu11 -O2 -Wall -Wextra -Werror -pthread -o /settings-server /src/main.c -lnghttp2 -lssl -lcrypto

FROM debian:bookworm-slim@sha256:99c0b25c46d0214d5a2091092e7908907dcaecd6a962cde0ac700acee222b6f3
RUN apt-get update \
 && apt-get install -y --no-install-recommends libnghttp2-14 libssl3 \
 && rm -rf /var/lib/apt/lists/*
COPY --from=build /settings-server /usr/local/bin/settings-server
ENTRYPOINT ["/usr/local/bin/settings-server"]
