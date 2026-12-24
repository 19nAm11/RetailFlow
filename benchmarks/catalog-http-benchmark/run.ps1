$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/../../scripts/compose-images.ps1"
$images = Get-RetailFlowImages
$suffix = [Guid]::NewGuid().ToString('N')
$pg = "rf-catalog-http-pg-$suffix"
$redis = "rf-catalog-http-redis-$suffix"
$runName = '{0:yyyyMMdd-HHmmss}-{1}' -f (Get-Date), $suffix.Substring(0, 8)
$out = (New-Item -ItemType Directory -Path (Join-Path 'TestResults/catalog-cache-benchmark' $runName)).FullName
$env:CATALOG_BENCH_OUTPUT = $out
$env:CATALOG_BENCH_POSTGRES_CONTAINER = $pg
$env:CATALOG_BENCH_REDIS_CONTAINER = $redis
$env:POSTGRES_USER = 'catalog_bench'
$env:POSTGRES_DB = 'catalog_bench'
$env:POSTGRES_PASSWORD = [Guid]::NewGuid().ToString('N')

try {
    Write-Output "Raw benchmark logs in $out"
    docker run -d --security-opt no-new-privileges --name $pg --cpus 2 --memory 512m -p '127.0.0.1::5432' --env POSTGRES_USER --env POSTGRES_DB --env POSTGRES_PASSWORD $images.postgres | Out-Null
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    docker run -d --security-opt no-new-privileges --name $redis --cpus 2 --memory 512m -p '127.0.0.1::6379' --cap-drop ALL --user redis --read-only --tmpfs /data $images.redis redis-server --save '' --appendonly no | Out-Null
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    for ($attempt = 0; $attempt -lt 30; $attempt++) {
        docker exec $pg pg_isready -q -h 127.0.0.1 -U catalog_bench -d catalog_bench
        if ($LASTEXITCODE -eq 0) { break }
        Start-Sleep -Milliseconds 500
    }
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    docker exec $redis redis-cli -e ping
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    $pgPort = (docker port $pg 5432/tcp).Split(':')[-1]
    $redisPort = (docker port $redis 6379/tcp).Split(':')[-1]
    $env:CATALOG_BENCH_POSTGRES = "Host=127.0.0.1;Port=$pgPort;Database=catalog_bench;Username=catalog_bench;Password=$env:POSTGRES_PASSWORD;Timeout=5"
    $env:CATALOG_BENCH_REDIS = "127.0.0.1:$redisPort"
    $metadata = [ordered]@{
        postgresImage = (docker inspect --format '{{.Image}}' $pg)
        redisImage = (docker inspect --format '{{.Image}}' $redis)
        containerCpuLimit = 2
        containerMemoryLimitMiB = 512
        dockerServer = (docker version --format '{{.Server.Version}}')
        dotnetSdk = (dotnet --version)
        head = (git rev-parse HEAD)
        apiAssemblySha256 = (Get-FileHash 'benchmarks/catalog-http-benchmark/bin/Release/net10.0/RetailFlow.Api.dll').Hash
    }
    $metadata | ConvertTo-Json | Set-Content (Join-Path $out 'environment.json')
    dotnet benchmarks/catalog-http-benchmark/bin/Release/net10.0/CatalogBenchmark.dll 2>&1 |
        Tee-Object -FilePath (Join-Path $out 'run.log')
    exit $LASTEXITCODE
}
finally {
    if ($pg -match '^rf-catalog-http-pg-[a-f0-9]{32}$' -and $redis -match '^rf-catalog-http-redis-[a-f0-9]{32}$') {
        docker rm -fv $pg $redis 2>&1 | Out-Null
    }
}
