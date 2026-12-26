# Dependency audit and patching

## Audit evidence

The [24 December PostgreSQL follow-up](security-review.md#24-december-2026--postgresql-publication-blocker) supersedes the Bookworm image result for the current development and test pin. The table below preserves the original scan.

Local audit on 2026-12-23 with Windows, Docker Desktop Linux amd64 (Engine 29.10.1), SDK 10.0.405, Node 24.24.0 and npm 11.21.3. Trivy 0.77.0 used the vulnerability database dated 2026-12-23 13:12 UTC. These are point-in-time package matches. A count can include multiple packages with the same CVE. Reachability and actual deployed images require separate review.

| Surface | Evidence and change |
| --- | --- |
| NuGet | Locked restores and transitive advisory queries against nuget.org found no reported vulnerabilities across seven solution projects and the standalone catalog benchmark. Added its missing lockfile. Aligned ASP.NET, EF Core, EF tooling and test packages at 10.0.16. A direct EF Relational reference keeps the PostgreSQL provider and API design package on the same patch. Retained the explicit cryptography patch. |
| npm | Clean install audited 266 packages including development dependencies with zero reported vulnerabilities. Direct versions now match the resolved lock exactly. The locked browser dependencies did not change. |
| GitHub Actions | Verified the four full commit pins in CI and performance workflows against upstream release tags. GitHub's reviewed advisory query returned zero matches for checkout 7.0.1, setup-dotnet 6.1.0, setup-node 6.3.0 and upload-artifact 7.0.2. Review setup-node major upgrades separately. The query does not analyze each action's bundled code. |
| Container inputs | Both Compose files used mutable tags. The new references include the upstream manifest digest. Testcontainers, k6 metadata and the catalog benchmark now derive service references from those files. Testcontainers 4.17.0 also pins its Ryuk 0.14.0 helper by digest. Trivy identified no scannable targets in that helper, so its vulnerability status is unknown. |
| Runtime | The checkout had a static Nginx configuration and no application Dockerfiles. Built new candidate images locally, without a registry push or production rollout. |

### Image findings

The previous column describes locally cached tags. The new columns refer to the pinned inputs or rebuilt outputs. H+C includes critical findings. Fixable means the scanner listed a fixed package version. It does not guarantee that a compatible vendor image exists.

| Linux amd64 image | Previous H+C | Total now | H+C now | Critical now | Fixable H+C |
| --- | ---: | ---: | ---: | ---: | ---: |
| API candidate | — | 26 | 0 | 0 | 0 |
| Worker candidate | — | 26 | 0 | 0 | 0 |
| Frontend candidate | — | 0 | 0 | 0 | 0 |
| ASP.NET 10.0.16 noble-chiseled-extra | — | 26 | 0 | 0 | 0 |
| Nginx 1.30 alpine-slim base | 9 (stable-alpine) | 19 | 9 | 0 | 9 |
| PostgreSQL 19.0 bookworm | 157 | 668 | 135 | 4 | 30 |
| RabbitMQ 4.4.2 management | 10 | 119 | 10 | 0 | 10 |
| Redis 8.12.2 alpine | 13 | 18 | 9 | 0 | 9 |
| Mailpit 1.35.1 | 29 | 12 | 3 | 0 | 3 |
| Keycloak 26.8.4 | 13 | 63 | 1 | 0 | 0 |

The API and Worker share 26 medium findings without a listed fix. The Nginx Dockerfile pins Alpine's signed BusyBox family and zlib updates. Remove the temporary package pins once the new base contains the fixes and passes the same checks. Alpine may retire package revisions. A failed build requires a reviewed refresh.

**Outstanding development risks**

- Prioritize PostgreSQL. The four critical matches were libsqlite3-0 (CVE-2025-7458), libxml2 (CVE-2026-6653), zlib1g (CVE-2023-45853) and the Go runtime in gosu (CVE-2025-68121). All 30 fixable high or critical matches were in gosu. Review the next vendor rebuild and Debian dispositions. Keep the database on its current version and libc family until a separately tested migration is available.
  The [final security review](security-review.md#rf-sec-08--critical-image-advisory-disposition--th-09-st-09) records vendor and executable evidence for all four matches, two remaining open library packages and a 21-case clean Alpine candidate check. The existing persistent image has yet to be migrated.
- Check RabbitMQ's gosu and OS updates, BusyBox in Redis and Mailpit, and Keycloak's OpenJDK package (CVE-2026-91403, no listed fix). Keep these services isolated. Do not promote the development stack to production.
- Build owners should review new findings each week, including scanner, SDK, Node, EF tool, Gitleaks, k6, Testcontainers helper and runner releases. The package audits alone do not cover their executable contents. A changed scanner archive requires an independently reviewed publisher checksum.

## Automated policy

[CI](../.github/workflows/ci.yml) runs on pull requests, merge groups, manual dispatch and Tuesdays at 05:37 UTC. Require **PR quality gate** in repository rules. [Dependabot](../.github/dependabot.yml) proposes weekly NuGet, npm, GitHub Actions, Dockerfile and Compose updates. Enable the dependency graph, alerts and security updates in repository settings and confirm file discovery in the Dependabot logs, especially the standalone benchmark and secondary Compose file. No automated merge is configured. [Dependabot ecosystem support](https://docs.github.com/en/code-security/reference/supply-chain-security/supported-ecosystems-and-repositories)

- Locked restore checks direct and transitive NuGet dependencies. Audit source failures NU1900/NU1905 and high or critical NU1903/NU1904 fail the job. npm uses `ci` and audits development packages too. High or critical advisories and audit errors fail the job. [NuGet audit](https://learn.microsoft.com/en-us/nuget/concepts/auditing-packages)
- [Pin checks](../scripts/check-dependencies.ps1) require exact npm versions, digest references and the reviewed action list with full commit SHAs and version comments. CI checks release resolution and the [GitHub advisory API](https://docs.github.com/en/rest/security-advisories/global-advisories). A moved tag, failed query or high or critical match blocks the gate. Keep workflow permissions read-only and checkout credentials disabled. Review workflow diffs before allowing execution. This format check cannot prevent a PR from modifying its own checks. [GitHub secure use](https://docs.github.com/en/actions/reference/security/secure-use)
- [Trivy](../scripts/scan-images.ps1) checks both bases, five development images and three final image IDs. The staging release scans the API, Worker, migration and smoke images. Final images use both vulnerability and secret detection. Any detected secret blocks publication and only its count is recorded. Fail on scan failures, missing inventories, unexpected IDs, detected end-of-life operating systems, missing managed application manifests, root runtime identities or any high or critical final image finding, even without a fix. Raw base and development findings produce visible warnings for triage. The final filesystem includes patched packages and the application. Development warnings do not authorize release of those images. Review the sanitized `image-findings` artifact within 14 days. [Trivy image scanning](https://trivy.dev/docs/latest/target/container_image/)
- A scheduled failure requires an owner to open a remediation PR. Missing evidence is a failed review. Local tests cannot establish hosted runner status, repository settings, image provenance or security of a deployed environment.

## Runtime boundaries

The API and Worker each build from source in a pinned SDK stage and copy only framework-dependent Release publish output into their runtime images. Chiseled Extra retains ICU and time-zone support without a shell or SDK. The [frontend build](../frontend/Dockerfile) serves compiled static assets without Node, npm or source dependencies. It uses a non-root Nginx process on port 8080. Use a clean checkout and public Vite configuration only. [API image](api-container.md) · [Worker image](worker-container.md) · [Microsoft container variants](https://learn.microsoft.com/en-us/dotnet/core/docker/container-images) · [Docker build guidance](https://docs.docker.com/build/building/best-practices/)

Run each application with a read-only root, all capabilities dropped, no new privileges and a bounded writable temporary mount. For example, after building the frontend, run this loopback-only static preview.

```sh
docker run --rm --read-only --cap-drop ALL --security-opt no-new-privileges:true --tmpfs /tmp:nodev,nosuid,noexec,size=64m --pids-limit 256 -p 127.0.0.1:18080:8080 retailflow-frontend:candidate
```

Route API traffic separately and configure [HTTPS through to Kestrel](http-security.md). Provide certificates, issuer, audience and connections at runtime through [protected configuration](secret-management.md). Persist and protect the API Data Protection key ring across replicas. The smoke test uses temporary keys and synthetic settings. It checks plaintext rejection, frontend routing and Worker startup with unavailable dependencies. It does not prove HTTPS readiness, durable keys or live broker processing in these images.

Local services bind published ports to loopback. Mailpit and Redis have read-only roots. Keycloak needs writable startup paths. PostgreSQL and RabbitMQ retain CHOWN, DAC_OVERRIDE, FOWNER, SETUID and SETGID for volume initialization and user switching. Their service processes ran as UID 999, as did Redis. Mailpit and Keycloak ran as UID 1000. Do not mount the Docker socket into application services. Testcontainers cleanup requires trusted, isolated Docker access. Never run untrusted PR jobs on a shared privileged runner.

## Repeat the checks

Use PowerShell 7.3+, Docker with Linux containers, the SDK in [global.json](../global.json), Node 24.24.0 and verified Trivy 0.77.0 on PATH. On the Linux CI runner [the installer](../scripts/install-trivy.sh) verifies the downloaded archive. Use fresh advisory databases. Run from the repository root.

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
./scripts/check-dependencies.ps1 -Online
foreach ($project in 'RetailFlow.slnx','benchmarks/catalog-http-benchmark/CatalogBenchmark.csproj') {
    dotnet restore $project --locked-mode --no-http-cache -p:NuGetAudit=true -p:NuGetAuditMode=all -p:NuGetAuditLevel=low -warnaserror:NU1900,NU1903,NU1904,NU1905
    dotnet list $project package --vulnerable --include-transitive --no-restore
    dotnet build $project -c Release --no-restore
}
npm --prefix frontend ci --include=dev
npm --prefix frontend audit --include=dev --audit-level=high
npm --prefix frontend run build
./tests/ci/image-policy.tests.ps1
./scripts/build-images.ps1
./tests/ci/runtime-images.tests.ps1
./scripts/scan-images.ps1
```

Run the [remaining quality gates](quality-gates.md) and scan the compiled assets for secrets. Local sanitized reports are under `TestResults/image-scans/<run-id>/`. Use a dedicated Docker daemon or workspace for builds because the local candidate tags are reused. The 2026-12-23 local run passed both builds, formatting, 142 unit and 601 integration tests with coverage floors, frontend lint, formatting, type check, production build, preview, 156 Vitest tests, 86 public browser tests and six isolated Playwright stack tests. The five-service Compose check used temporary volumes, generated credentials and no published ports. All three runtime smoke checks and the ten-image scan completed locally.

## Review and patch procedure

1. **Assign and triage.** The build owner records the alert, affected graph or digest, package, installed and fixed versions, affected platforms, vendor status, runtime exposure and available mitigations. Escalate actively exploited or critical issues immediately. Review high findings within one business day and medium or low findings during weekly maintenance. Record the responsible engineer, target date and next review date for unresolved items.
2. **Prepare a focused PR.** Verify publisher, upstream release notes, provenance where available and required migrations. Review install scripts, new transitive packages, workflow permissions and lockfile integrity changes. Keep major upgrades separate. Use exact package references and regenerate locks with `dotnet restore <project> --use-lock-file --force-evaluate` and `npm --prefix frontend install --save-exact <package>@<version>` (add `--save-dev` for tooling). Keep the SDK, runtime, EF tool and shared EF packages compatible.
3. **Refresh images and actions.** Obtain the manifest digest with `docker buildx imagetools inspect <repository>:<version>`. Review architecture support, then update the tag and digest together. Check every Compose consumer. Resolve action releases to full upstream commits, review their diffs and update every workflow plus the exact release comments. Update pinned binary checksums only after publisher verification.
4. **Verify and approve.** Attach dated before/after reports and test results. Require an independent maintainer to review the change and security owners to review any deferred risk with a named owner, mitigation and expiry. Do not suppress a failing gate. Rebuild and rescan the actual registry digest on every deployment architecture before promotion. Stage the immutable image and verify login, authorization, reservations, Worker health and rollback compatibility.
5. **Roll out and monitor.** Keep the previous approved digest and lockfiles. Watch HTTP failures, queue lag, database errors and authentication failures. On regression, stop rollout and revert the PR or restore a compatible previously approved image. Never delete database volumes or downgrade a changed data format as a shortcut. Reassess exposure before rollback to a vulnerable version and follow the [incident procedure](secret-management.md) for suspected compromise.
