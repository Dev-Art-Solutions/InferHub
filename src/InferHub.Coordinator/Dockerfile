# Build context is the repo root — the coordinator needs InferHub.Shared and the root
# Directory.Build.props (TFM + <Version>):
#
#   docker build -f src/InferHub.Coordinator/Dockerfile -t inferhub-coordinator .

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
WORKDIR /src

# Restore against the manifests alone so editing a .cs file doesn't re-download the world.
COPY Directory.Build.props nuget.config ./
COPY src/InferHub.Shared/InferHub.Shared.csproj                   src/InferHub.Shared/
COPY src/InferHub.Shared.Postgres/InferHub.Shared.Postgres.csproj src/InferHub.Shared.Postgres/
COPY src/InferHub.Coordinator/InferHub.Coordinator.csproj         src/InferHub.Coordinator/
RUN dotnet restore src/InferHub.Coordinator/InferHub.Coordinator.csproj -a "$TARGETARCH"

COPY src/InferHub.Shared/          src/InferHub.Shared/
COPY src/InferHub.Shared.Postgres/ src/InferHub.Shared.Postgres/
COPY src/InferHub.Coordinator/     src/InferHub.Coordinator/
RUN dotnet publish src/InferHub.Coordinator/InferHub.Coordinator.csproj \
        -c Release -a "$TARGETARCH" --no-restore -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app

# curl is here only so HEALTHCHECK has something to call; the runtime image ships without it.
RUN --mount=type=bind,source=deploy/docker/install-ubuntu-packages.sh,target=/tmp/install-ubuntu-packages.sh \
    sh /tmp/install-ubuntu-packages.sh curl

COPY --from=build /app .

# D6 — load-bearing, and NOT interchangeable with ASPNETCORE_URLS.
#
# appsettings.json pins "Urls": "http://localhost:5080". ASPNETCORE_URLS is loaded by the
# ASPNETCORE_-prefixed provider into *host* configuration, which the appsettings.json layer
# then overrides — so ASPNETCORE_URLS loses and the app binds loopback, where nothing outside
# the container can reach it. Setting the "Urls" key directly (unprefixed env vars are layered
# after appsettings.json) is what actually wins. Verified at runtime, not assumed.
ENV Urls=http://+:8080

# The vector store's writable home, and it has to be BOTH of these lines.
#
# `USER app` (below) cannot write /app, so the default DataDirectory of ./data/vectors resolves
# to /app/data and the coordinator dies at startup with "Access to the path '/app/data' is
# denied" the moment VectorStore:Enabled=true. Pointing the default at /data fixes the bare
# image.
#
# The mkdir+chown is what fixes the *volume* case, and it is not optional either: Docker seeds a
# fresh named volume from the image's contents at the mount point — including its ownership — and
# a mount point that does not exist in the image is created root-owned, which `app` cannot write.
# So `-v vol:/data` failed for exactly the same reason, which is why the documented compose stack
# was broken too and nobody noticed: INFERHUB_VECTORS_ENABLED defaults to false.
#
# Verified by pulling the published image on a clean machine and enabling the store, which is the
# only way this class of bug is ever found.
RUN mkdir -p /data && chown app:app /data
ENV VectorStore__DataDirectory=/data/vectors

# Affinity persistence (phase 30) writes under /data too when Affinity:Persistence=file. Same trap
# as the vector store: the default ./data/affinity resolves to /app/data, which `app` cannot write.
# The /data chown above covers the parent; this points the default at it. Inert unless persistence is on.
ENV Affinity__DataDirectory=/data/affinity

# Node profiles (phase 43) write under /data when Fleet:Profiles:Persistence=file — the sixth
# instance of the same trap, and the reason the default stays relative in ProfileOptions. Inert
# unless persistence is on.
ENV Fleet__Profiles__DataDirectory=/data/profiles
ENV Fleet__Groups__DataDirectory=/data/groups
# Phase 157: text jobs, inert unless Jobs__Persistence=file. Same /data the volume is chowned for (21 D7).
ENV Jobs__DataDirectory=/data/jobs
# Phase 162: batches' records, answers and output files, inert unless Batches__Persistence=file.
ENV Batches__DataDirectory=/data/batches
# Users (phase 154): users.json and the OAuth clients and grants beside it, when Users:Enabled. The permissions trap again.
ENV Users__DataDirectory=/data/users

# Durable image jobs (phase 56) write under /data when Images:Jobs:Persistence=file — the SEVENTH
# instance of the same trap. Inert unless persistence is on, and unlike its six predecessors this
# one holds user content: a finished picture lives here for Images:Jobs:RetentionSeconds and is
# unlinked the moment it is delivered, evicted or expires.
ENV Images__Jobs__DataDirectory=/data/images

# ChatGPT sign-in (phase 103) keeps this coordinator's host id and its encrypted sessions under /data
# — the eighth instance. Inert unless a `Type: chatgpt` provider is configured. Mount a
# volume at /data or a container restart forgets the sign-in (and the host id with it).
ENV ChatGpt__DataDirectory=/data/chatgpt

# The relay cache (phase 123) keeps blobs under /data when Relay:Cache:Enabled=true. Same trap as the
# others: ./data/relay is /app/data under USER app. Inert unless the cache is on.
ENV Relay__Cache__DataDirectory=/data/relay

# The relay's supply (phase 124) keeps supplied models under /data when Relay:Supply:Enabled=true, and an
# offline import reads only under /import — mount the disk there (read-only is enough). Inert unless on.
ENV Relay__Supply__DataDirectory=/data/supply
ENV Relay__Supply__ImportDirectory=/import

# The audit trail (phase 125) appends day files under /data when Audit:Enabled=true — ./data/audit would be
# /app/data under USER app, the permissions trap once more. Inert unless the trail is on.
ENV Audit__DataDirectory=/data/audit

# Node certificates (phase 127): the CA key and the record of what was issued, under /data when Identity:Enabled=true.
# Losing the volume means every node enrolls again. Inert unless identity is on.
ENV Identity__DataDirectory=/data/identity

# The points book (phase 175), under /data when Community:Enabled=true. Without a volume here a container restart loses
# every point anybody earned. Inert unless the community is on.
ENV Community__DataDirectory=/data/community

EXPOSE 8080

# Non-root. The runtime image ships this user for exactly this purpose.
USER app

HEALTHCHECK --interval=30s --timeout=3s --start-period=10s --retries=3 \
    CMD curl --fail --silent http://localhost:8080/health || exit 1

ENTRYPOINT ["dotnet", "InferHub.Coordinator.dll"]
