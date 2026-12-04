# syntax=docker/dockerfile:1.7
# PostgreSQL with the subspace-stats-db schema (MIT,
# https://github.com/gigamon-dev/subspace-stats-db), pinned to one commit and
# checked by sha256. To move to a newer schema, change STATS_DB_COMMIT, add the
# new change scripts below in date order with their sha256, and rebuild.
FROM postgres:17-alpine@sha256:f9cf3e1f0066f0eb0c48707d864f0ac5941e9ff454a072077d97a4d278d07d73

ARG STATS_DB_COMMIT=866be8c9bca1fdce7596c5bd2b0f03cec778daf2

# The change scripts, numbered so they apply in date order.
ADD --chmod=0644 --checksum=sha256:5d719a3a5598a3257c847ef8015ef9ee623e9baddbe9ed59939e31ce535da7bf \
    "https://raw.githubusercontent.com/gigamon-dev/subspace-stats-db/${STATS_DB_COMMIT}/Change%20Scripts/2025-03-24-v1.0.0-full.sql" \
    /schema/01-2025-03-24-v1.0.0-full.sql
ADD --chmod=0644 --checksum=sha256:a5469b890da314a01277628f39af1d2e3eae158876c60b8d9906091fdd1fcf9e \
    "https://raw.githubusercontent.com/gigamon-dev/subspace-stats-db/${STATS_DB_COMMIT}/Change%20Scripts/2025-10-18-v2.0.0-league.sql" \
    /schema/02-2025-10-18-v2.0.0-league.sql
ADD --chmod=0644 --checksum=sha256:c0e4e363b0a0589862426db0e18d3e02c3c1397a6bf22f6fd4f008436827904d \
    "https://raw.githubusercontent.com/gigamon-dev/subspace-stats-db/${STATS_DB_COMMIT}/Change%20Scripts/2026-03-11-v2.1.0-league.sql" \
    /schema/03-2026-03-11-v2.1.0-league.sql
ADD --chmod=0644 --checksum=sha256:cd56109877706c9f739dd325b5339d76bd974fead7c05d6e5250e1d5a0c5c992 \
    "https://raw.githubusercontent.com/gigamon-dev/subspace-stats-db/${STATS_DB_COMMIT}/Change%20Scripts/2026-03-22-v2.2.0-mmr.sql" \
    /schema/04-2026-03-22-v2.2.0-mmr.sql
ADD --chmod=0644 --checksum=sha256:36eadb182054d857f0d5f624891a5806c33cc2057dc93ab37d09965663960c1d \
    "https://raw.githubusercontent.com/gigamon-dev/subspace-stats-db/${STATS_DB_COMMIT}/Change%20Scripts/2026-05-09-v2.3.0.sql" \
    /schema/05-2026-05-09-v2.3.0.sql

# ADD --chmod also sets the directory it creates; make it searchable.
RUN chmod 0755 /schema

COPY --chmod=0755 init-stats-db.sh /docker-entrypoint-initdb.d/10-init-stats-db.sh
