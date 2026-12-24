# Optional local Redis

The Compose `redis` profile runs `redis:8.12.2-alpine` on a dedicated network and publishes `127.0.0.1:6379` by default. The instance is for local development and uses loopback access without a password. Snapshot and append-only persistence are disabled, and the data directory is in memory. [Redis Docker image](https://hub.docker.com/_/redis) · [Docker port publishing](https://docs.docker.com/engine/network/port-publishing/)

## Start and check Redis

From the repository root, use the optional profile with Docker Desktop running. The shared Compose file requires `POSTGRES_PASSWORD` for interpolation. Set it in your ignored `.env` as described in the [local PostgreSQL guide](local-postgresql.md). The command below starts Redis by itself. Set `REDIS_PORT` in `.env` if the default port is occupied.

```powershell
docker compose -p retailflow-local --profile redis up --detach --wait --wait-timeout 30 redis
docker compose -p retailflow-local --profile redis ps redis
docker compose -p retailflow-local --profile redis exec -T redis redis-cli -e ping
```

Expect `healthy` in Compose and `PONG` from Redis. [Redis PING](https://redis.io/docs/latest/commands/ping/)

## Application settings and disabling Redis

Both .NET hosts default to `Redis:Enabled=false`. To enable store product detail caching, set `Redis__Enabled=true`, `Redis__ConnectionString=127.0.0.1:6379`, and `Redis__CatalogNamespace=retailflow-local` in the API process environment. Match the port to `REDIS_PORT` if you override it. Use a distinct namespace for each deployment and database sharing the same Redis instance, and use the same namespace on replicas of that API deployment. The Worker runs independently of the cache.

Store detail requests run `StoreRead` authorization before accessing the cache. Redis stores the global product summary only. The API uses PostgreSQL for misses and Redis errors, with a 50 ms budget per attempted Redis operation. Successful product changes invalidate the summary after PostgreSQL commits. A fill from an earlier read may publish its value only if the Redis entry still matches the state it observed before querying PostgreSQL. Positive entries have a jittered 45–60 second TTL, with the elapsed database read time deducted before filling. [Cache design and rollout criteria](catalog-cache-evaluation.md)

To disable Redis, set `Redis__Enabled=false`, leave `Redis__ConnectionString` unset or empty, and omit the `redis` profile on future starts. If Redis is already running, stop only that service.

```powershell
docker compose -p retailflow-local --profile redis stop redis
```

PostgreSQL remains the source of truth for order state, stock balances, reservations, and idempotency. The API and Worker start without Redis, and the order-processing design keeps those decisions in PostgreSQL transactions. [RetailFlow inventory source-of-truth decision](adr/0002-postgresql-inventory-source-of-truth.md)
