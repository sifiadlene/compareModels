FROM debian:bookworm-slim@sha256:734a72b3d6142a71993b4bc580ca01d8ca687f77a2c422d96a961d3376b179bc
RUN apt-get update \
    && apt-get install -y --no-install-recommends ca-certificates socat \
    && rm -rf /var/lib/apt/lists/* \
    && groupadd --gid 1000 workload \
    && useradd --uid 1000 --gid 1000 --create-home workload
COPY copilot-runtime runtime.node start-runtime drop-workload check-state /opt/copilot/
RUN chown -R root:root /opt/copilot && chmod 0555 /opt/copilot/*
