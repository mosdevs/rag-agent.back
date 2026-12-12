#!/bin/bash
set -eu
# MongoDB requires replica-set keys to be private and owned by its runtime account.
cp /run/secrets/mongo_replica_key /data/configdb/replica.key
chown mongodb:mongodb /data/configdb/replica.key
chmod 400 /data/configdb/replica.key
exec /usr/local/bin/docker-entrypoint.sh mongod --replSet rs0 --bind_ip_all --keyFile /data/configdb/replica.key
