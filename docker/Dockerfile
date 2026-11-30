# JellyfinMod image: stock Jellyfin with the JellyfinMod plugin preinstalled (PHASE7 §4.8, S5).
#
# Nothing is compiled here. The build context is the release directory scripts/build-release.sh
# writes: this file, the entrypoint and package/ (JellyfinMod.dll, logo.png, meta.json and
# jellyfinmod-web.zip). The plugin assembly is architecture-independent, so the same context builds
# for amd64 and arm64; build it on the host that runs it, or with buildx for another platform.

# The host is pinned by digest, never by a moving tag: a host upgrade is a deliberate image release
# that runs the upstream merge routine (PHASE7 §3.4). This digest reports Jellyfin 12.4.0 (tag
# 12.4.20261026-211555, the same digest as 12.4 on 2026-11-30; there is no 12.4.0 tag).
ARG JELLYFIN_IMAGE=jellyfin/jellyfin@sha256:fea863d0cd9ec445985d9c75fc6ed64e38a1d2766cf0c250a33d553f4fc1b771
FROM ${JELLYFIN_IMAGE}

LABEL org.opencontainers.image.title="JellyfinMod" \
      org.opencontainers.image.description="Stock Jellyfin with the JellyfinMod plugin preinstalled" \
      org.opencontainers.image.licenses="GPL-2.0-only" \
      org.opencontainers.image.source="https://github.com/capische/jellyfin-mod"

COPY package/ /opt/jellyfinmod/plugin/
COPY jellyfinmod-entrypoint.sh /usr/local/bin/jellyfinmod-entrypoint

# The web directory stays inside the container, stock on every recreate, and the plugin rewrites
# index.html in it at startup. Only the directory itself changes owner: the engine writes a
# temporary file and renames it over index.html, which needs write access to the directory, not to
# the root-owned files in it. Recursing would copy the whole web client into a new layer.
# 1000:1000 is the runtime user the documentation uses; root can write regardless. Any other user
# still starts cleanly: the plugin reports web_root_read_only and serves the interface at /web-mod.
RUN chmod 0755 /usr/local/bin/jellyfinmod-entrypoint \
    && chmod -R a+rX /opt/jellyfinmod \
    && chown 1000:1000 "${JELLYFIN_WEB_DIR}" \
    && chmod 0775 "${JELLYFIN_WEB_DIR}"

ENTRYPOINT ["/usr/local/bin/jellyfinmod-entrypoint"]
