# syntax=docker/dockerfile:1

FROM postgres:16-bookworm

RUN apt-get update \
    && apt-get install -y --no-install-recommends pgbackrest ca-certificates \
    && rm -rf /var/lib/apt/lists/* \
    && mkdir -p /etc/pgbackrest /var/log/pgbackrest /var/spool/pgbackrest \
    && chown -R postgres:postgres /etc/pgbackrest /var/log/pgbackrest /var/spool/pgbackrest \
    && chmod 750 /etc/pgbackrest /var/log/pgbackrest /var/spool/pgbackrest

COPY docker/postgres-pitr/docker-entrypoint-pitr.sh /usr/local/bin/docker-entrypoint-pitr.sh
RUN chmod 755 /usr/local/bin/docker-entrypoint-pitr.sh

ENTRYPOINT ["docker-entrypoint-pitr.sh"]
CMD ["postgres"]
