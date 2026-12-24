# Generate Container Apps deployment fragments. No Azure login or secret values needed.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Api','Worker','Migration','Topology','Recovery','Rebuild')][string]$Service,
    [Parameter(Mandatory)][ValidatePattern('\A(?!.*--)[A-Za-z][A-Za-z0-9-]{1,22}[A-Za-z0-9]\z')][string]$VaultName,
    [switch]$WithRedis
)
$ErrorActionPreference = 'Stop'
$bindings = [ordered]@{}
if ($WithRedis -and $Service -ne 'Api') { throw 'Only the API uses the optional catalog cache.' }
switch ($Service) {
    Api {
        $bindings.Database__ConnectionString = 'retailflow-api-db'
        if ($WithRedis) { $bindings.Redis__ConnectionString = 'retailflow-api-redis' }
    }
    Worker {
        $bindings.Database__ConnectionString = 'retailflow-worker-db'
        $bindings.Messaging__ConnectionUri = 'retailflow-worker-amqp'
    }
    Migration { $bindings.Database__ConnectionString = 'retailflow-migration-db' }
    Topology { $bindings.Messaging__ConnectionUri = 'retailflow-topology-amqp' }
    Recovery {
        $bindings.Database__ConnectionString = 'retailflow-recovery-db'
        $bindings.Messaging__ConnectionUri = 'retailflow-recovery-amqp'
    }
    Rebuild { $bindings.Database__ConnectionString = 'retailflow-rebuild-db' }
}

[pscustomobject]@{
    secrets = @(foreach ($name in $bindings.Values) {
        @{
            name = $name
            keyVaultUrl = "https://$VaultName.vault.azure.net/secrets/$name"
            identity = 'system'
        }
    })
    env = @(foreach ($entry in $bindings.GetEnumerator()) {
        @{ name = $entry.Key; secretRef = $entry.Value }
    })
}
