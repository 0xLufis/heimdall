# Security, Encryption & Compliance Specification

This document provides the technical specification for cryptographic controls, data protection at rest and in transit, the exclusion of personal data from agent file reports, and TISAX (VDA ISA 6.0) / GDPR compliance mappings implemented across Heimdall.

---

## 1. Threat Model & Protection Objectives

Industrial Operational Technology (OT) networks connect edge controllers with enterprise services. In this environment, security risks include:

* **Compromise of Sensitive Factory Spatial Data**: Plant layouts (`FloorPlan.SvgContent`) reveal proprietary machinery placement, assembly sequencing, and throughput capacity.
* **Unauthorized Command Injection**: Malicious or corrupted commands sent to IPCs or PLCs could alter machine state, disrupt assembly lines, or damage physical equipment.
* **Credential & License Theft**: Soft-PLC runtime licenses (`SoftwareAsset.LicenseKey`) and system access tokens must be protected against local disk inspection and database backup leaks.
* **Inadvertent PII Ingestion**: Edge agents reporting changes of recipe and project files must never ingest personal user data, browser histories, or credentials (section 5).

```text
┌─────────────────────────────────────────────────────────────────────────────┐
│                             DEFENSE-IN-DEPTH                                │
│                                                                             │
│  [ Transport Security ]                                                     │
│  └── HTTPS terminated at the reverse proxy (TLS 1.3 recommended; mTLS for   │
│      kiosk terminals), MQTT 5 over mutual TLS with device certificates      │
│      (shared agent key on plain TCP during migration), SSL for PostgreSQL   │
│                                                                             │
│  [ Identity, Sessions & PKI ]                                               │
│  └── Better-Auth sessions and MFA policy, security-group claims; trust      │
│      store (AD CS / Heimdall CA) for kiosk computer and user certificates   │
│                                                                             │
│  [ Field-Level Authenticated Encryption at Rest ]                           │
│  └── AES-256-GCM with unique 96-bit nonces and 128-bit authentication tags  │
│                                                                             │
│  [ Cryptographic Command Signing & Fail-Secure Verification ]               │
│  └── RSA-SHA256 signed commands and double-signed plugins, verified on edge │
│      daemons prior to execution                                             │
│                                                                             │
│  [ Edge Secrets at Rest ]                                                   │
│  └── Owner-only agent.json and key files (0600 / SYSTEM + Administrators    │
│      ACL), AES-256-GCM spool records, spool key DPAPI-wrapped on Windows    │
│                                                                             │
│  [ Personal Data Exclusion in Agent File Reports ]                          │
│  └── Recipe watcher skips browser profiles, hives, histories and keys       │
│                                                                             │
│  [ Multi-Tenant Isolation & Least Privilege ]                               │
│  └── EF Core Global Query Filters & separated DML/DDL database roles        │
└─────────────────────────────────────────────────────────────────────────────┘
```

---

## 2. AES-256-GCM Field-Level Encryption

To protect confidential data at rest independently of database-level encryption, Heimdall implements field-level authenticated encryption using **AES-256-GCM (Galois/Counter Mode)** (NIST SP 800-38D).

### 2.1 Cryptographic Parameters

* **Cipher**: `AES-256-GCM` authenticated symmetric encryption.
* **Key Size**: 256 bits (32 bytes): the SHA-256 hash of `HEIMDALL_ENCRYPTION_KEY` (at least 32 characters), read on first use. Outside Development / Test a missing key is an error; Development and Test fall back to a built-in key.
* **Initialization Vector (Nonce)**: 96 bits (12 bytes), generated freshly for every encryption operation using a cryptographically secure random number generator (`RandomNumberGenerator.Fill`).
* **Authentication Tag**: 128 bits (16 bytes), verifying ciphertext integrity and authenticity.
* **Serialized Wire Format**:
  $$\text{Payload} = \text{Base64}\Big(\text{Nonce}\,[12\text{B}] \;\mathbin{\Vert}\; \text{Tag}\,[16\text{B}] \;\mathbin{\Vert}\; \text{Ciphertext}\,[N\text{B}]\Big)$$

### 2.2 Protected Entities & Fields

| Entity | Encrypted Property | Sensitivity Level | Justification |
| :--- | :--- | :--- | :--- |
| **`FloorPlan`** | `SvgContent` | **Confidential** | Proprietary plant layout geometry and machine coordinates. |
| **`SoftwareAsset`** | `LicenseKey` | **Confidential** | Commercial Soft-PLC and SCADA activation keys. |
| **`LicenseAsset`** | `LicenseKeyEncrypted` | **Confidential** | License keys of tracked software licenses. |
| **`ClientCertificateRecord`** | `PrivateKeyPem` | **Restricted** | Private keys kept for issued certificates (e.g. the server countersigning certificate). |
| **`TrustedCaCertificate`** | `PrivateKeyPem` | **Restricted** | Private key of the Heimdall CA. |

The BFF encrypts its own sensitive `auth` columns with the same key material (HKDF-derived, purpose-separated keys; `server/utils/fieldEncryption.ts`): `auth.mfa_enrollment.secret_encrypted` / `pending_secret_encrypted` (AES-256-GCM, bound to the user id) and `auth.mfa_backup_code.code_digest` (HMAC-SHA-256; see section 8.1).

`QueuedAgentCommand.Payload` and `ClientPc.SystemMetadata` are not encrypted (`system_metadata` is a GIN-indexed `jsonb` column).

### 2.3 Entity Framework Core ValueConverter

Field encryption is handled transparently on database writes and reads via `EncryptedStringConverter` in `AppDbContext`:

```csharp
public class EncryptedStringConverter : ValueConverter<string, string>
{
    public EncryptedStringConverter(byte[] masterKey)
        : base(
            plain => Encrypt(plain, masterKey),
            cipher => Decrypt(cipher, masterKey))
    {
    }

    public static string Encrypt(string plaintext, byte[] key)
    {
        if (string.IsNullOrEmpty(plaintext)) return plaintext;

        byte[] nonce = new byte[12];
        RandomNumberGenerator.Fill(nonce);

        byte[] plainBytes = Encoding.UTF8.GetBytes(plaintext);
        byte[] cipherBytes = new byte[plainBytes.Length];
        byte[] tag = new byte[16];

        using var aesGcm = new AesGcm(key, 16);
        aesGcm.Encrypt(nonce, plainBytes, cipherBytes, tag);

        byte[] combined = new byte[nonce.Length + tag.Length + cipherBytes.Length];
        Buffer.BlockCopy(nonce, 0, combined, 0, 12);
        Buffer.BlockCopy(tag, 0, combined, 12, 16);
        Buffer.BlockCopy(cipherBytes, 0, combined, 28, cipherBytes.Length);

        return Convert.ToBase64String(combined);
    }

    public static string Decrypt(string cipherPayload, byte[] key)
    {
        if (string.IsNullOrEmpty(cipherPayload)) return cipherPayload;

        byte[] combined = Convert.FromBase64String(cipherPayload);
        if (combined.Length < 28) throw exciting CryptographicException("Ciphertext payload truncated.");

        byte[] nonce = new byte[12];
        byte[] tag = new byte[16];
        byte[] cipherBytes = new byte[combined.Length - 28];

        Buffer.BlockCopy(combined, 0, nonce, 0, 12);
        Buffer.BlockCopy(combined, 12, tag, 0, 16);
        Buffer.BlockCopy(combined, 28, cipherBytes, 0, cipherBytes.Length);

        byte[] plainBytes = new byte[cipherBytes.Length];
        using var aesGcm = new AesGcm(key, 16);
        aesGcm.Decrypt(nonce, cipherBytes, tag, plainBytes);

        return Encoding.UTF8.GetString(plainBytes);
    }
}
```

---

## 3. Edge Cryptographic Key Management & Storage

The agent's secrets are the agent key (`HEIMDALL_AGENT_KEY`), the local API key, the extension API key, PLC and broker passwords, the client-certificate password and plugin secret settings. They are **not encrypted at rest**: they are protected by file permissions, so anyone with administrative rights on the machine (or its disk) can read them.

### 3.1 Configuration and environment files

* **`agent.json`** (and `agent.json.bak`): readable and writable by the service account only. The agent writes both with mode 0600 on Linux and with an explicit ACL for SYSTEM, Administrators and the service account on Windows (inheritance removed), and tightens an existing file when it loads it (`AgentConfigStore`, `RestrictedFile`). The Linux package installs it as `/var/lib/heimdall-agent/config/agent.json`, owned by `heimdall-agent`, mode 0600; `install-service.ps1` restricts `%ProgramData%\Heimdall` (configuration and state, `state\plugins` included) to SYSTEM and Administrators: `icacls /inheritance:r /grant:r` on the folder without `/T`, so Windows re-applies the inherited entries to everything below (the `Users: Read` inherited from `%ProgramData%` is gone) while explicit entries below stay, such as the LocalService grant on the kiosk browser profile, which LocalService reaches through the default traverse privilege. The MSI sets the same protected ACL on the folder (`MsiLockPermissionsEx`), which files created later inherit; whether Windows Installer also re-applies it to files that existed before an upgrade was not verified, so run the `icacls` line there. A `HEIMDALL_CONFIG_DIR` or `HEIMDALL_STATE_DIR` outside `%ProgramData%\Heimdall` is restricted by neither.
* **`agent.env`** (Linux, `/etc/heimdall/agent.env`): root-owned, mode 0600, read by systemd before it starts the service as `heimdall-agent`; the service cannot change it. On Windows the service environment lives in the service's registry key (administrators only).
* **`GET /api/config`** and the plugin API return the configuration with secrets masked (by name, and plugin settings by their schema, section 3.3).

### 3.2 Key files in the state directory

`local-api.key` and `spool.key` are written with `RestrictedFile` (0600 on Linux; on Windows the explicit SYSTEM / Administrators / service-account ACL, applied before the content is written); `spool.key` is in addition DPAPI-protected (`LocalMachine`) on Windows. Earlier versions of this document described a DPAPI / HKDF "machine binding envelope" (`CrossPlatformSecureStorage`, `master.seed`) for configuration secrets: that code was never used by the agent and has been removed.

### 3.2a Spool Encryption at Rest

Offline telemetry spool records are encrypted with AES-256-GCM (`SpoolEncryptionMode` `AES_256_GCM` / `DPAPI`; `Plaintext` disables it). The data key lives in `<state dir>/spool.key`, DPAPI-protected (`LocalMachine`, application entropy) with an administrators-only ACL on Windows and mode 0600 on Linux; details in `docs/architecture/EDGE_AGENT_AND_PROTOCOLS.md` section 6. Crash dumps (`<spool>/crash_dumps`: reason, exception, stack trace, environment) are not encrypted. On Windows the default spool directory is `<install dir>\telemetry_spool` under Program Files, which neither installer restricts, so local users can read them there; point `HEIMDALL_SPOOL_DIR` below `%ProgramData%\Heimdall` where that matters.

### 3.3 Local HTTP API Key

The agent's local HTTP API (port 5998, `docs/architecture/EDGE_AGENT_AND_PROTOCOLS.md` section 1.3) listens on loopback unless `AGENT_URLS` widens it. Configuration writes, report triggers, the simulated ADS toggle and the diagnostic dump require `X-Heimdall-Local-Key`: `HEIMDALL_LOCAL_API_KEY`, or a 256-bit key the agent generates into `<state dir>/local-api.key` (0600 on Linux; on Windows an explicit ACL for SYSTEM, Administrators and the service account with inheritance removed, applied before the content is written). Keys are compared in constant time and refused calls are logged with the caller's address. `GET /api/config` returns the configuration with secrets redacted.

### 3.4 Fail-Closed Defaults Outside Development / Test

A missing secret never opens a path in any environment other than Development and Test (the backend logs each at start-up, `StartupSecurityPosture`):

* **`HEIMDALL_AGENT_KEY` unset**: the embedded MQTT broker refuses every client (`NotAuthorized`) and ingestion rejects reports. With a key, clients must present it (constant-time comparison); only Development / Test also accept an empty password or `heimdall-dev-agent-key` (`AgentKeyPolicy`, also used by MQTT ingestion and the agent HTTP endpoints).
* **MQTT topic ACL** (every environment): an agent connection is bound to the machine identifier in its user name (`heimdall_agent:{machineIdentifier}`) and may publish only that device's `system_info` / `plc_memory` / `telemetry` / `events` (last will included) and subscribe only to its own `commands`; the backend's ingestion client uses a per-process secret, not the agent key. An agent may not publish a retained message or leave a retained will (refused and disconnected, security review r10 C-2): the broker would keep them in memory without a limit and replay them to the ingestion client on every reconnect; no agent message needs retain. Agents without an identity in the user name are refused unless `MQTT_REQUIRE_AGENT_IDENTITY=false` (upgrade window, no device isolation for those agents). Details and the ACL for an external broker: `EDGE_AGENT_AND_PROTOCOLS.md` section 1.4. On the TLS listener the device comes from the client certificate, not the user name (section 4 item 5).
* **MQTT broker identity** (agents with `MqttUseTls`): the broker certificate must match the host name and, in this
  order, be or chain to a certificate of `MqttTrustedBrokerCertificatesPem` (a pin for a broker whose certificate an
  enterprise or public CA issued), else be issued by the Heimdall CA for server authentication (marked in the trust
  bundle, section 11), else, while the bundle has no marks, chain to any CA of `TrustedCaCertificatesPem` (logged as
  not pinned; the trust bundle push switches the agent to the pinned check), else the operating system's store
  decides. Together with the issuance rule of section 9 no tenant can pose as every agent's broker and collect the
  fleet-wide agent key.
* **Device identity**: agent reports are matched to client PCs by machine identifier only; a MAC address already held by a PC with another machine identifier makes the report fail, host names are never matched (also not for crash reports, which are refused when no client PC has their identifier and so never stored without one), and queued commands reach only the device whose machine identifier they name (`EDGE_AGENT_AND_PROTOCOLS.md` section 1.4). The identifier inside a payload must be the topic's device (mismatches are quarantined), and client PCs for unknown devices are created only within a per-minute and a total limit (`Ingestion:AutoRegistration`). A registration by an organisation user (`POST ClientPc`, an Active Directory host import, or a changed MAC address of a PC that never reported) is a claim, not proof of ownership: the device's first report adopts the PC without an organisation (read-only and not commandable for tenants) and keeps the claim (`system_metadata.OrganizationClaim`, server-managed) until a system administrator assigns the PC (security review r9 B-4). The device's first message of any kind adopts the PC (system report, PLC block, telemetry batch, event, lifecycle or crash report, even a quarantined message; security review r10 A3-5: a PLC block before the first system report used to keep the claimant's organisation), and rows that message writes are not the claimant's. An imported host is such a claim too, and every imported host names an OU approved for `read_write` (security review r10 A3-1: the import used to create the PC in the importer's organisation as already reported, and an empty OU path skipped the approval). Device-bound enrolment (a per-device token or certificate the agent presents) would let the claim be proven without an administrator; it is not implemented.
* **MQTT resource bounds**: the embedded broker closes a connection whose packet announces more than `MQTT_MAX_PACKET_SIZE` (default 4 MiB) before buffering it; ingestion lanes drop non-coalescable messages beyond twice the lane capacity or 256 MiB pending in total; quarantined payloads are capped at 64 KiB and expire after 14 days (`EDGE_AGENT_AND_PROTOCOLS.md` section 1.4).
* **`COPIA_WEBHOOK_SECRET` unset**: `POST /api/v1/Copia/webhook` answers 503. With a secret, `X-Copia-Signature-256` is required (401 when missing or wrong; a missing header used to skip verification).
* **`BETTER_AUTH_URL` or `BETTER_AUTH_TRUSTED_ORIGINS` over plain http, or a pattern origin** (security review r10
  B-8): under `NODE_ENV=production` the BFF does not start with an `http:` `BETTER_AUTH_URL` or trusted origin (no
  `Secure` session cookie) unless `HEIMDALL_ALLOW_HTTP_ORIGIN=true`, or with a trusted origin that is a pattern
  (`*`, `https://*.example.com`) or not an absolute origin (`server/utils/authSecret.ts`).
* **`BETTER_AUTH_SECRET` unset or a published value**: the BFF does not start under `NODE_ENV=production` (`server/utils/authSecret.ts`: unset, blank, or a dev / example secret from this repository), and `docker-compose.prod.yml` has no default for it. The secret signs session cookies and keys the Identity Studio session cookie, so a known value would let anyone forge a Studio session for any user id.
* **`HEIMDALL_MASTER_PRIVATE_KEY` unset**: commands are not queued (503), see section 4.
* **Dev features** (`HEIMDALL_ENABLE_DEV`, `*FeatureFlags:EnableDevFeatures`) stay off in the Production environment on the backend and the agent (`DevFeaturesRefusedInProduction`, logged); they need Development, or an explicit flag in another environment such as Staging. This covers every dev-only endpoint, including the agent's simulated ADS toggle. Debug features (`HEIMDALL_ENABLE_DEBUG`) are not refused by the environment.
* **Release builds contain neither the dev nor the debug features** (section 3.5): the runtime switches above are only the second gate, inside dev builds.

### 3.5 Dev and Debug Features Are Compiled Out of Release Builds

Dev shortcuts and debug features (raw dumps, exports, inspection UI) exist only in dev builds, one build flag for both, so a misconfigured switch in a release deployment cannot turn them on:

* **Backend and agent** (C#): the `HeimdallDevFeatures` MSBuild property (`Directory.Build.props`; true for Debug, false for Release, `-p:HeimdallDevFeatures=true|false` overrides) defines `HEIMDALL_DEV`. Only then are compiled in: the backend's dev endpoints (`auth/dev-login`, `auth/dev-impersonate`, `SystemSettings/dev-override`, `SystemSettings/dev-reset-defaults`, `DiagnosticSnapshot/dev-seed` (the same organisation and organisation-less-PC rules as a real capture), unsigned `POST plugin`, the simulated Active Directory discovery `ActiveDirectory/ous`, `test-connection`, `preview-import`, read from the plant dataset `fixtures/enterprise_plant_dataset.json` (no dataset: no OUs, `test-connection` answers `NoDataset`); the `*.Dev.cs` controller partials), the anonymous "Dev Administrator" for unauthenticated requests (`DevAdministratorFallback`), the developer exception page, Swagger UI and the dev CORS origins; the agent's ADS simulation server, `MinimalOpcServer`, simulated PLC memory reporter, their DI registrations and the local API's simulation sections and `POST /api/ads/toggle`. Debug features under the same flag: the backend's `DiagnosticSnapshot/{id}/raw-dump`, `ClientPc/{id}/telemetry/raw-dump` and `ClientPc/{id}/snapshots/{snapshotId}/download` (in the `*.Dev.cs` partials), the agent's `GET /api/diagnostics/dump` (`DebugDiagnosticsApi`), live OPC UA node values in `/api/status`, and the `DIAGNOSTIC_DUMP` command (always refused by a release agent). A release build ignores `HEIMDALL_ENABLE_DEV` and `HEIMDALL_ENABLE_DEBUG` (`DevFeaturesNotInBuild`, `DebugFeaturesNotInBuild`, warned at start-up); inside dev builds `HEIMDALL_ENABLE_DEBUG` stays the runtime gate. `DevFeatureBuildTests` reflects over the built assemblies in both configurations; `just check-release-backend` runs it against `-c Release`.
* **Web app and BFF** (Nuxt): the build-time constant `__HEIMDALL_DEV__` is true for `nuxi dev` and Vitest, false for `nuxi build` (`HEIMDALL_DEV_BUILD=true|false` overrides). Dev-only Nitro routes and plugins live in `server/dev/`, which Nitro does not scan; `nuxt.config.ts` registers them in dev builds only: `/api/ad-mock/**`, `/api/simulator/**`, `/api/auth/sso/simulate` (with its Better-Auth plugin), the bootstrap-administrator, kiosk-bypass-notice and devtools plugins. The constant also removes the kiosk dev bypass and demo kiosk tokens, the BFF's synthetic administrator, the client-side test-session route bypass, the simulator control panel and the claims evaluation sandbox from production bundles, and the debug UI: the components in `app/components/debug/` (diagnostic snapshot panel, alert-rule preview sandbox, persona simulation tab, submenu and bar), loaded only through `__HEIMDALL_DEV__`-guarded `defineAsyncComponent`, the raw-stream delta option and the persona-simulation guard; the debug flags (`enableDebugFeatures`, app and BFF) are constant `false` there, and the BFF warns at start-up when a dev / debug switch is set on such a build. The BFF has no debug-only routes. `just check-release-frontend` greps a production `.output` for the dev routes and the dev / debug markers.
* **Packaging**: Dockerfiles, `scripts/package.py`, `deployment/` scripts and the MSI build publish `-c Release` and `nuxi build` without the flags (the Dockerfiles' build args `HEIMDALL_DEV_FEATURES` / `HEIMDALL_DEV_BUILD` default to `false`). A dev-feature release for a demo is an explicit, separate build (Developer Guide section 3.8). Staging (`docker-compose.staging.yml`) is such a build on purpose: it runs the debug features with the dev features switched off, so its images are not the release artifacts; `docker-compose.prod.yml` builds those.

---

## 4. Signed Remote Command Execution Pipeline

To eliminate the risk of unauthorized remote command execution, edge agents execute a queued command only when it carries a valid RSA signature:

```text
[ Backend API ]                                                    [ Edge Daemon ]
       │                                                                  │
       │ 1. Admin queues a command (e.g. UPDATE_CONFIG, INSTALL_PLUGIN)   │
       │ 2. The backend signs the envelope (ICommandSigner):              │
       │    EnvelopeSignature = Sign_RSA(SHA256(type, target machine,     │
       │      issuedAt, expiresAt, nonce, payload), PrivateKey)           │
       │    one key for every command type and for plugin manifests:      │
       │    HEIMDALL_MASTER_PRIVATE_KEY; temporary RSA-2048 key only in   │
       │    Development / Test, elsewhere queuing answers 503             │
       │ 3. Enqueues in backend.queued_agent_commands                     │
       │                                                                  │
       │────── 4. Next system_info report: commands topic (MQTT 5) ──────►│
       │          SystemInfoResponse { ServerCommand[] }                  │
       │                                                                  │
       │                                                                  │ 5. CommandAuthenticator:
       │                                                                  │    target == own machine id,
       │                                                                  │    within validity window,
       │                                                                  │    Verify_RSA(envelope, sig,
       │                                                                  │      ServerPublicKey),
       │                                                                  │    nonce unused (ledger)
       │                                                                  │
       │                                                                  │─┐ [Signature Valid]
       │                                                                  │ │ Execute Command
       │                                                                  │◄┘
       │                                                                  │
       │                                                                  │─┐ [Signature Invalid / Missing]
       │                                                                  │ │ Fail-Secure: Reject
       │                                                                  │ │ (SignatureVerificationFailed),
       │                                                                  │ │ logged as a warning
       │                                                                  │◄┘
```

1. **Signing** (RSA-SHA256, PKCS#1 v1.5): every command is signed by the backend when it is queued, with the single key behind `ICommandSigner` (`Heimdall.Infrastructure/Security/CommandSigner.cs`). Callers cannot supply a signature. The signed data is the envelope `CommandEnvelope.Canonicalize` (`Heimdall.Contracts/Security`): a header line, the upper-cased command type, the target client PC's machine identifier, issue and expiry time (Unix ms), a 128-bit nonce and the payload, one per line with the payload last. Commands live `CommandEnvelope.DefaultLifetime` (3 days; at most 7) and are not delivered after they expired. A client PC that never reported a machine identifier cannot receive commands (409 / skipped).
   * `UPDATE_CONFIG` (`POST /api/v1/AgentCommand/{clientPcId}/update-config`), `FILE_CHECK` (`POST /api/v1/AgentCommand/{clientPcId}/file-check`; both 404 for a client PC outside the caller's organization), `SET_MASTER_POLICY` (`POST /api/v1/SystemSettings/push-agent-master-policy`, one organization's agents: the given or the caller's active organization; every organization only with `allOrganizations: true`), `INSTALL_PLUGIN` (`PluginService`) and `TRIGGER_DIAGNOSTIC_SNAPSHOT` (`ControllerRepository.CreateDiagnosticSnapshotAsync`).
   * The key is `HEIMDALL_MASTER_PRIVATE_KEY` (PEM). Without it, a temporary RSA-2048 key is generated at startup and used in Development and Test only (agents cannot verify it after a backend restart). In every other environment the endpoints that queue commands answer 503 (`SigningKeyUnavailableException` for the plugin endpoints) and the diagnostic-snapshot trigger is queued unsigned. RSA-4096 is not used for command signing; the 4096-bit keys are the Heimdall CA keys (section 9).
   * Commands are not signed when they are dispatched: a row written straight into `queued_agent_commands` stays unsigned and agents reject it.
   * **Compatibility window**: while `HEIMDALL_LEGACY_COMMAND_SIGNATURES` is not `false` (default on), commands also carry the old payload-only signature in `ServerCommand.signature`, which agents that predate the envelope verify. Such signatures can still be replayed against those agents; set the variable to `false` once every agent runs a version with `CommandAuthenticator`. Current agents ignore payload-only signatures unless `AllowLegacyCommandSignatures` is set in `agent.json` (default off; only for an agent that must take commands from an older backend).
2. **Transmission**: The base64-encoded signature is attached to `ServerCommand.Signature` and delivered in the `SystemInfoResponse` published on the device's `commands` topic after its next `system_info` report.
3. **Edge Verification**: `CommandAuthenticator` (agent, `CommandHandling/`) rebuilds the envelope with the agent's own machine identifier (a command for another machine fails even if its target field is rewritten), checks the validity window (5 minutes clock skew tolerated, so agents need a synchronised clock (NTP); the backend measures each agent's offset from its live reports and records an `AgentClock` event when it exceeds the tolerance; lifetime at most 7 days) and the signature against `ServerPublicKey`, then records the nonce in `state/command-nonces.json` (`CommandReplayGuard`, kept until the command expired, survives restarts). A replayed, re-typed, altered, expired or misaddressed command is rejected. An accepted `UPDATE_CONFIG` / `SET_MASTER_POLICY` payload is applied without a second payload-signature check, but it may not weaken verification: a payload that turns on `AllowUnsignedCommands`, `AllowLegacyCommandSignatures` or `AllowUnsignedPlugins`, clears `ServerPublicKey` or moves `Environment` away from `Production` is rejected as a whole (`ConfigurationService.WeakensCommandSecurity`); those switches are changed in `agent.json` on the host. On the backend, `update-config` lets an `EndpointConfigManagement` holder change operational settings only (`AgentConfigUpdatePolicy`: intervals, limits, recipe watch directories, plugin restart and per-plugin settings, PLC drivers, and the trust bundle only as the backend's exact current bundle); trust and transport anchors (`ServerPublicKey`, `TrustedCaCertificatesPem`, `BackendUrl`, authentication, MQTT / TLS, plugin policy switches, directories, extension API, encryption and PII settings) and unknown keys need `SystemAdministration` (403), so an endpoint manager cannot re-point an agent at another broker or key.
4. **Fail-Secure Rejection**: If the signature does not match or is empty, the command is rejected (`ErrorCode.SignatureVerificationFailed`). Without a `ServerPublicKey` every command is rejected. The development switch `AllowUnsignedCommands` (accept unsigned commands without a key) exists only in dev-feature builds (`HEIMDALL_DEV`) and is refused there too while `agent.json` says `"Environment": "Production"` (the default); release builds ignore it and log that they do. The agent logs the rejection and reports the outcome of every command on its events topic (source `AgentCommand`: type, nonce, outcome and reason, never the payload); the backend stores it in `backend.agent_events` and marks the command `failed` with the reason (or `completed`).

5. **Device identity on the broker: device certificates** (security review r10 C-1, owner decision: mutual TLS with the
   Heimdall PKI). Before, the broker admitted every agent of every organisation by the one fleet-wide
   `HEIMDALL_AGENT_KEY` and took the device from the user name `heimdall_agent:<machine identifier>`, so any key holder
   could act as any device. Now:
   * **TLS listener** (`MQTT_TLS_PORT`, 8883): a client certificate is required. The handshake accepts a time-valid
     certificate that chains to the trust store and was issued directly by a Heimdall CA; at CONNECT
     `MqttDeviceAuthenticator` also requires a registered, not revoked entry in `client_certificates` and binds it:
     a certificate an organisation issued is accepted only for a device that is still that organisation's client PC (and
     the PC it named, if any); a platform administrator's certificate for any device. Certificates of external (AD,
     imported) CAs never make MQTT identities: their administrators choose the names.
   * **Identity**: exactly one SAN URI `urn:heimdall:machine:<id>`, the TLS client-authentication usage, not a CA, not
     the server's own identifier (`MqttDeviceCertificate`). Host names, the common name and e-mail names are ignored,
     so a tenant certificate for one of its host names (or the wildcard of review A3-2, refused since) is no MQTT
     identity. The identifier is compared exactly, as ingestion does, so a device whose identifier differs only in
     letter case is another device. A user name that names another device is refused (`BadUserNameOrPassword`); the
     topic ACL and ingestion then use the certificate's device.
   * **Server certificate**: `MQTT_TLS_CERTIFICATE_PATH` (PKCS#12), else issued by the active Heimdall CA for
     `MQTT_TLS_HOSTNAMES` (serverAuth only, key encrypted in `client_certificates`, renewed 30 days before expiry). The
     TLS host names are reserved platform host names: no tenant gets a certificate for them (review sweep-08). Agents
     check it against the Heimdall CA of their trust bundle and the host name (`MqttBrokerTrust`).
   * **Transition** (`MQTT_DEVICE_AUTHENTICATION`): `CertificateOrSharedKey` (default) still admits the shared key on
     the plain listener, logs a warning for every such connection, and **pins** a device the first time it connects
     with a valid certificate (`backend.mqtt_device_pins`): from then on the shared key is refused for it, its open
     shared-key sessions are closed, and an unbound legacy session may not use its topics. `CertificateOnly` admits no
     agent on the plain listener; only the backend's in-process ingestion client (per-process secret) stays there.
     Production: switch to `CertificateOnly` once the fleet is migrated (`PRODUCTION_AND_STAGING_GUIDE.md`, migration
     procedure); the start-up log and `GET /api/v1/admin/mqtt-ingestion` (`deviceAuthentication`) show how many
     recently seen client PCs still use the shared key.
   * **Enrolment**: the agent generates its key on the host (`<state>/mqtt/device-key.pem`, readable only by the
     service account and administrators) and a signing request; `POST /api/v1/CertificateManagement/mqtt-device` issues
     the certificate from the request and sends it to the agent in a signed `SET_MASTER_POLICY`
     (`MqttClientCertificatePem`). The private key never leaves the host. Every issuance is audited
     (`MqttDeviceCertificateIssued`).
   * **Renewal** (automatic): the agent requests a certificate for a fresh key over its certificate-authenticated MQTT
     session (`heimdall/devices/{id}/certificate_renewal`; never over the shared key, never forwarded to a subscriber).
     The backend re-checks the session's certificate as at CONNECT (revoked or expired since: refused, session closed),
     requires the device to be pinned (an unpinned device cannot renew), issues for the same client PC, identifier and
     organisation with the old lifetime, delivers it like the first one and audits it (`MqttDeviceCertificateRenewed`).
     One request per device per minute, one issued renewal per 12 hours. The old certificate stays valid until it
     expires (not revoked: a lost delivery must not lock the device out; revoke it under PKI when that matters). The
     agent switches to the new key only after the new certificate connected. An expired certificate cannot renew: the
     operator enrols the device again.
   * **Agent HTTP endpoints** (`crash-telemetry`, `recipe-changed`, `tickets/machine-raised`): a request signed with the
     device key (`DeviceRequestSignature`: certificate, timestamp, nonce and RSA-PSS SHA-256 signature over method, path
     from `/api/` on, timestamp, nonce and body hash, in `X-Heimdall-Device-*` headers; mTLS is not available behind the
     reverse proxy). `DeviceRequestVerifier` accepts a timestamp within 5 minutes and each nonce once (in memory, per
     backend instance, 10 minutes), verifies the signature with the presented certificate and then the certificate with
     the broker's own check (`IMqttDeviceAuthenticator.CheckCertificateAsync`). The device the handler uses is the
     certificate's; a body or header naming another one is refused (403). A request with any signature header is judged
     by the signature alone. Without a signature, `MQTT_DEVICE_AUTHENTICATION` applies here too
     (`AgentRequestAuthenticator`): in `CertificateOrSharedKey` the shared key works with a warning but is refused for a
     pinned device; in `CertificateOnly` it is refused (the BFF service key on `machine-raised` stays).
   * **Fail closed**: a registry or pin lookup that fails refuses the connection (`ServerUnavailable`).

   Residual risk while `CertificateOrSharedKey` is on: a key holder can still act as every device that has not been
   pinned yet (and could submit a signing request in such a device's name: compare the public key fingerprint the
   endpoint returns with the one the agent logs before issuing in bulk). Commands are still signed, not encrypted; the
   device key now exists, so secret-bearing command fields could be encrypted to it (not done). The nonce cache of
   signed HTTP calls is per backend instance: with several instances behind a load balancer a captured request could be
   replayed once per instance within the 5-minute window. Signed HTTP calls are rate-limited by client address until
   verified (the rate limiter runs before the signature check). Tracked in
   `docs/TODO/agent.TODO.md` ("Device identity on the broker").

---

## 5. Personal Data in Agent File Reports

Edge agents report hardware, OS, software and driver inventories and PLC values (EDGE_AGENT_AND_PROTOCOLS.md); they
collect no process list and do not scan or inventory the file system. The only part of the agent that reads and
reports files is the recipe watcher (`RecipeWatcherService`): for each file below the directories in
`RecipeWatchDirectories` (default `recipes` and `cnc_programs` in the install directory; an operational setting that
endpoint managers can change with `UPDATE_CONFIG`) it reports the full path, name, size and SHA-256 when the file is
created, changed, renamed or deleted (`POST /api/v1/DiagnosticSnapshot/recipe-changed`). To keep personal data and
secrets out of those reports (GDPR Article 25, privacy by design), `SensitivePathFilter` excludes the directories and
files below: the watcher does not enter an excluded directory and does not open, hash or report an excluded file, also
when a watch directory contains them. A watch directory that lies inside an excluded directory is not watched at all
(a warning in the agent log). Directories match by whole path segments, ignoring case: `History` excludes a directory
named History anywhere in the path, not `BatchHistory`.

### 5.1 Excluded directories (not entered)

* **Browser profiles and session stores**:
  * `AppData/Local/Google/Chrome`, `AppData/Local/Microsoft/Edge`, `AppData/Roaming/Mozilla`
  * `AppData/Local/BraveSoftware`, `AppData/Local/Opera Software`
  * `.config/google-chrome`, `.config/chromium`, `.mozilla`
  * any directory named `Cookies`, `History`, `Login Data`, `Web Data` or `Sessions`
* **Operating system internals and profiles**: `Windows/WinSxS`, `Windows/System32/config`, `Windows/ServiceProfiles`,
  `Users/Default`
* **Developer stores**: `node_modules`, `.git`

### 5.2 Excluded files (never opened)

* User registry hives and their logs: `NTUSER.DAT*`, `UsrClass.dat*`
* Shell histories: `.bash_history`, `.zsh_history`, `.history`, `ConsoleHost_history.txt` (PowerShell)
* SSH files and private keys: `id_rsa`, `id_ed25519`, `id_ecdsa`, `known_hosts`, `*.pem`, `*.key`
* Operating system hives and memory images: `sam`, `security`, `system`, `pagefile.sys`, `hiberfil.sys`, `swapfile.sys`

Every other file below a watch directory is reported, whatever its type: the lists keep personal data out, they are not
an allow-list of recipe formats. A path can still name a person (a watch directory below `C:\Users\<name>`), so point
`RecipeWatchDirectories` at plant directories, not at user profiles.

### 5.3 Process data

The agent does not collect the command lines of running processes, so there is nothing of them to scrub (an earlier, unused `ProcessSecretScrubber` was removed).

---

## 6. TISAX VDA ISA 6.0 Compliance Mapping

The platform aligns with the **VDA Information Security Assessment (VDA ISA 6.0)** catalog for **Assessment Level 3 (High Protection Needs)**. Each row separates what the code enforces (**Code**) from what the deployment must provide (**Deployment**):

| VDA ISA ID | Control Name | Heimdall Implementation | Verification Evidence |
| :--- | :--- | :--- | :--- |
| **ISA 1.1** | **Identity & Access Management** | **Code**: multi-tenant authentication via Better-Auth in the BFF; the backend validates the session bearer on `[Authorize]` endpoints and on the SignalR hub. Deny by default: an authorization fallback policy requires an authenticated caller on every endpoint without `[Authorize]` / `[AllowAnonymous]`, and `AnonymousEndpointAuditTests` pins the list of anonymous actions (its allow-list is the authoritative inventory; a new anonymous action fails the test until it is added there with what protects it). Anonymous by design, all under `/api/v1`: `GET certificatemanagement/trust-bundle`, `GET certificatemanagement/crl`, `POST certificatemanagement/ocsp` and `GET certificatemanagement/ocsp/{request}` (public CA data, revocation list and CA-signed OCSP answers); `POST pki/workstation-identity`, `POST terminal/tickets` and `GET terminal/stations/{key}` (BFF service key `X-Heimdall-Service-Key`; the station view also needs the workstation identity and answers only for stations bound to that workstation, section 9.1); `POST Copia/webhook` (HMAC, section 3.4); `POST integrations/task-trackers/webhooks/{connectionId}` (the connection's webhook secret, an HMAC-SHA256 signature or token; refused without one in every environment); `POST tickets/machine-raised` skips the user session but requires the agent key (`X-Heimdall-Agent-Key`) or the BFF service key (`X-Heimdall-Service-Key`), whichever header is presented decides (`MachineCallerKeys`; 503 outside Development / Test when neither is configured); with the agent key the station must be bound to the device named in `X-Heimdall-Machine-Identifier` (403 otherwise; the shared agent key does not authenticate the device, so this is a binding check), and the answer is only the ticket id and number; `POST DiagnosticSnapshot/crash-telemetry` and `recipe-changed` skip the user session but require a device signature (`X-Heimdall-Device-*`, the device is the certificate's) or the agent key in `X-Heimdall-Agent-Key` (`AgentRequestAuthenticator`: refused for a device pinned to its certificate and in `CertificateOnly`; section 4 item 5); `machine-raised` takes the device signature as well (the station must be bound to the certificate's device). In Development with dev features (and in the test host), unauthenticated calls act as a dev administrator; release builds do not contain that fallback (section 3.5). MQTT: outside Development / Test the broker accepts only `HEIMDALL_AGENT_KEY` and ingestion requires it as `x-agent-key`; in every environment the broker's topic ACL holds each agent to its own device's topics (section 3.4). MFA: TOTP enrollment in the BFF, persisted in `auth.mfa_enrollment` (secret AES-256-GCM encrypted with a key derived from `HEIMDALL_ENCRYPTION_KEY`) and `auth.mfa_backup_code` (keyed digests); not yet enforced on mutations (section 8.1). **Deployment**: unique `HEIMDALL_AGENT_KEY`, `BETTER_AUTH_SECRET` and `HEIMDALL_ENCRYPTION_KEY` (backend and frontend; the compose files ship placeholders); dev features off. | `BetterAuthHandler`; `AgentKeyPolicy` (broker, ingestion, agent HTTP endpoints); unit tests in `auth.test.ts`. |
| **ISA 1.2** | **Tenant & Data Isolation** | **Code**: EF Core Global Query Filters scope inventory items, client PCs, tickets, agent events, queued commands, audit logs, personnel and security groups, templates, parts catalogues (suppliers, asset templates, spare-part policies), OU certificate rules and AD OU approvals by `organization_id` (rows without an organization are visible to every tenant and changed only in the platform scope, `TenantWriteScope`: tickets and inventory items included, review r9 A-5), and client certificates strictly (organization-less certificates are platform certificates, hidden from tenants); SignalR events go to `org:{id}` groups only. The BFF reads tickets from the backend as the caller and partitions its ticket decoration cache by the session's organisation (`FRONTEND_AND_PWA.md`, section 1.3); every other read is the backend's, called by the browser on `/api/v1` with its session cookie. This is application-level isolation: there is no row-level security in the database, and raw SQL bypasses the filters. **Deployment**: none beyond least-privilege database roles (ISA 2.3). | `MultiTenancyAndGovernanceTests` verify tenant isolation across all repositories; `TicketTenancyIsolation.test.ts` the BFF side. |
| **ISA 1.3** | **Role-Based Access Control** | **Code**: role catalog in `SecurityConstants` (`system_admin`, `heimdall_admin`, `it_admin`, `engineering_admin`, `engineer`, `technician`, `operator`, ...) mapped to authorization policies (`ItAdministration`, `EndpointConfigManagement`, `MaintenanceOperations`, ...). Platform administrators are the `SystemAdministration` holders, `system_admin`, `heimdall_admin`, `admin` and `plant_director`: `TenantScopeMiddleware` leaves their requests unscoped (every organisation's rows), so `admin` and `plant_director` are platform-wide roles, not organisation roles. Role mappings supported via Entra ID and Active Directory security groups. Role changes (BFF): nobody changes their own role; a role is granted only below the granter's rank and only users below it are administered (`canGrantRole` / `canAdministerUser` in `app/utils/roles.ts`; ranks: `system_admin` > platform admins > IT / engineering administration > others); only `system_admin` and `heimdall_admin` act at their own rank. Enforced on Better-Auth's `/api/auth/admin/*` (`adminGuard.ts`) and on every Identity Studio write (`studioWriteGuard.ts`: user writes need a user-administrator role, organisation writes a Heimdall administrator, seeding / tools / anything else `system_admin`; role read from the database, not the Studio cookie). Admin Role Delegation (System Settings, `system_admin` only; both switches off unless stored as `true`, `app/utils/adminRoleDelegation.ts`): `heimdallAdminIsPseudoItAdmin` lets `heimdall_admin` / `admin` act as IT administrators (backend claims transformer; BFF-only `ItAdministration` routes such as `/api/security-groups/*` through `requirePolicy` in `server/utils/authz.ts`; UI flags follow the same value via `GET /api/system/admin-role-delegation`); `allowEngineeringAdminUserCreation` lets `engineering_admin` create and administer accounts in the main app (enforced by `adminGuard.ts` on `/api/auth/admin/*`; Identity Studio user writes stay with platform administrators). The BFF reads the effective setting as the caller (`GET /api/v1/systemsettings/admin-role-delegation/effective`, readable by every signed-in user, so an engineering administrator sees the stored value instead of a refusal) and treats an unreadable value as off. **Deployment**: map the directory groups. | Dynamic claims transformer and API authorization policies. |
| **ISA 2.1** | **Cryptography & Key Management** | **Code**: AES-256-GCM for the columns in section 2.2; RSA-SHA256 signatures for agent commands (RSA-PKCS1-SHA256 or ECDSA-SHA256 for plugin user signatures); RSA-4096 Heimdall CA. `HEIMDALL_ENCRYPTION_KEY` is required outside Development / Test, where a built-in development key is the fallback. **Deployment**: generate and protect `HEIMDALL_ENCRYPTION_KEY`, `HEIMDALL_MASTER_PRIVATE_KEY` (required to sign plugin packages and commands outside Development / Test) and the agents' `ServerPublicKey`. | `EncryptedStringConverter` tests (`DatabaseTests`, `PiiSafeScannerAndSecurityTests`); the key check runs on first encryption, not at startup. |
| **ISA 2.2** | **Transport Security** | **Code**: Kestrel serves plain HTTP (5099 / 5001). The embedded broker serves MQTT 5 over TLS with device certificates (8883, mutual TLS, TLS 1.2 / 1.3) and, during the fleet migration, plain TCP (1883) with the agent key; `MQTT_DEVICE_AUTHENTICATION=CertificateOnly` closes 1883 to agents and binds it to loopback (section 4 item 5). Commands are signed; no gRPC. The BFF accepts the kiosk certificate header `X-Client-Cert` only from `HEIMDALL_TRUSTED_PROXIES` with `HEIMDALL_TRUST_CLIENT_CERT_HEADER=true` (section 9.1). **Deployment**: the TLS reverse proxy (TLS 1.2+, TLS 1.3 recommended; mTLS for kiosk terminals); 8883 open to the agent VLAN, 1883 restricted to it until `CertificateOnly` and then closed at the firewall (the backend's own client uses loopback); `SSL Mode=Require` in the PostgreSQL connection strings (none of the shipped ones set it); Redis `requirepass` (set in the compose files). | `Program.cs` Kestrel endpoints; `MqttBrokerService`; `server/utils/terminalAuth.ts`; nginx snippet in `PRODUCTION_AND_STAGING_GUIDE.md`. |
| **ISA 2.3** | **Least Privilege & Role Separation** | **Code**: `infra/database/init/01-init-roles.sh` creates a DDL role (`ef_admin`) and DML roles (`dotnet_backend`, `nuxt_frontend`). The shipped backend connection strings do not use the separation yet: dev and staging connect as `ef_admin`, `docker-compose.prod.yml` as the database owner (`POSTGRES_USER`). The web server (BFF) connects as `nuxt_frontend` in production and staging, with read and write access to the `auth` schema only (`infra/database/frontend-role.sh`, `just prod-frontend-db-role`). The backend, agent and frontend images run as non-root users. **Deployment**: run the backend as `dotnet_backend` and migrations as `ef_admin`. | `01-init-roles.sh`; `USER` in `src/backend/Dockerfile`, `src/agent/Dockerfile`, `src/frontend/web/Dockerfile`. |
| **ISA 5.1** | **System Auditability & Logging** | **Code**: change logging in `audit_logs` (security group mappings, Lua access requests, escalation matrices, organisation time zones and diagnostic snapshots; section 7), command outcomes, clock, crash and lifecycle events in `agent_events`, dead-letter quarantine in `malformed_telemetry_quarantine`. `audit_logs` is append-only in the database except for the retention sweep (trigger, section 7 item 5); `agent_events` is not write-protected. Retention: `Audit:RetentionDays` 365, `AgentEvents:RetentionDays` 90 (section 7). **Deployment**: against a compromised runtime role, also revoke `UPDATE` / `DELETE` / `TRUNCATE` on `audit_logs` from it. | Dedicated database tables with UTC timestamps and user attribution. |
| **ISA 5.2** | **Network Segmentation** | **Code**: separate listeners for the IT management plane (HTTP/JSON, 5099 / 5001) and OT telemetry (MQTT 5, 1883) in the same backend process; the agent spools reports locally during network partitions (`LocalTelemetrySpooler`). **Deployment**: firewall / VLAN separation between the networks. | Agent `LocalTelemetrySpooler` and architecture topology. |

---

## 7. Audit Trail & Log Retention

1. **System Audit Trail (`backend.audit_logs`)**:
   Captures these administrative changes: security group mappings (created, changed, deleted, by users and through the automation API, and automation membership syncs), Lua access requests (filed, approved, invalidated), escalation matrix versions, organisation time-zone changes, diagnostic snapshot captures, client PC organisation assignments and moves (`ClientPcOrganizationAssigned` / `ClientPcOrganizationMoved`) and trust-store CA organisation bindings (`TrustedCaOrganizationChanged`); no other change is recorded in this table. Fields: `id`, `user_id`, `user_name`, `action`, `entity_type`, `entity_id`, `old_values_json`, `new_values_json`, `ip_address`, `organization_id`, `timestamp`.
2. **Agent events (`backend.agent_events`)**:
   Events per client PC (source, level, message, time; tenant-scoped through the PC's organisation). These sources
   write them:
   * `AgentCommand` (agent, on its events topic): the outcome of every command the agent receives (section 4 item 4).
     `Info` when it was executed; `Warning` when it failed or was rejected. A rejection covers every authentication
     failure: a signature that does not verify, a missing envelope signature, a command for another machine, an issue or
     expiry time out of range (clock skew), a replayed nonce. The message is `<command type> rejected: <reason>`, the
     event id `command:<nonce>`; the command's payload is never included. Forged, replayed and misaddressed commands
     therefore appear centrally as `Warning` rows of source `AgentCommand` with the outcome `rejected` (if the agent can
     reach the broker; results are not spooled). No other agent event reports unauthorized access or tampering.
   * `AgentLifecycle` (agent, events topic): start, stop, connection-lost and recovery reports, with the classification
     of the previous run. `Info` for orderly transitions; `Warning` for an unknown or unreported stop and a lost
     connection; `Error` when the previous run crashed or was killed, or the agent stopped on a fault; `Critical` when
     the previous run ended without any shutdown (power loss).
   * `AgentClock` (backend, from report timestamps): `Warning` when the agent's clock is more than 5 minutes off the
     backend's (it then rejects signed commands), `Info` when it is back within tolerance.
   * `AgentCrash` (backend, from crash reports, section 3.4): `Critical` "Agent crashed (exit code N): reason" on the PC
     whose machine identifier the report names.
   * `DiagnosticSnapshot` (backend): `Information` when a user captures a diagnostic snapshot of the PC.
   * `Extension.<source>` (agent, events topic): events that plugins with `localapi` and local integrations post to
     the agent's extension API, forwarded with the level the caller chose (`Info`, `Warning`, `High` or `Critical`).
     The source prefix keeps them apart from the agent's own sources (an extension cannot post as `AgentCommand` or
     `AgentLifecycle`), but a `Critical` row of this source says only what the extension claims.
3. **Dead-Letter Quarantine (`backend.malformed_telemetry_quarantine`)**:
   Corrupted, oversized, or unparseable telemetry payloads (and payloads claiming another device than their topic) are routed into quarantine with the source machine identifier, channel, parse error explanation and at most 64 KiB of the raw payload (Base64) for forensic analysis.
4. **Retention Policy** (`RetentionSweeper`, hourly, every organisation): audit rows are deleted when they are older than `Audit:RetentionDays` (default 365 days; automotive auditing guidelines expect at least 12 months, so do not set less), agent events when older than `AgentEvents:RetentionDays` (default 90 days), and agent commands `AgentCommands:RetentionDays` (default 90 days) after they were processed or expired. Agent events are also deleted with their client PC (and follow it when it moves to another organisation). Quarantine records are deleted after `Telemetry:QuarantineRetentionDays` (default 14 days): the table is fed by whatever reaches the broker. Database backups keep what they contain; their retention is the operator's.
5. **Immutability of audit rows** (`AuditLogAppendOnlyTrigger` in `Heimdall.Shared/Data/DatabaseObjects`, created by the baseline migration): a PostgreSQL trigger on `backend.audit_logs` refuses every `UPDATE`, and every `DELETE` and `TRUNCATE` unless the transaction has set `heimdall.audit_retention` to `on` (`set_config(..., true)`, transaction-local). Only the retention sweep sets it (and the dev seed's wipe, `seed_data/seed_pipeline.py`); no application code path updates or deletes audit rows. What this does not cover: a database role that owns the table can still disable the trigger or set the flag itself, so it guards against application code and mistakes, not against an attacker with the runtime role's database credentials; revoke `UPDATE` / `DELETE` / `TRUNCATE` on `audit_logs` from the runtime role and give the retention job its own role if that is required (section 6, ISA 5.1). Agent events are not write-protected: they move with their client PC between organisations and are deleted with it.

---

## 8. Multi-Factor Authentication (MFA) Governance

To balance stringent security compliance (TISAX ISA 1.1) with operator usability on the factory floor, Heimdall enforces role-based **MFA Timeout Thresholds**:

| Role / Group | Re-Authentication Interval | Enforcement Rationale |
| :--- | :--- | :--- |
| **`SystemAdministrator`** | **Always (Every Session)** | Maximum privilege level. Full tenant access and impersonation authority requires continuous challenge. |
| **`Engineer`** | **Once a week (7 days)** | Balances OT change management authority with daily engineering station workflows. |
| **`Technician`** | **Once a month (30 days)** | Minimizes distraction during physical line interventions while ensuring periodic identity verification. |
| **Custom Groups** | **Configurable** | Custom intervals defined per security group via `/dashboard/admin/system-settings`. |

### 8.1 Live Session Evaluation Engine (backend `MfaPolicyController`)

The policy evaluates session freshness as:
$$\Delta t = t_{\text{current}} - t_{\text{last\_mfa}}$$
and reports a required challenge when $\Delta t > \text{Threshold}_{\text{role}}$. The policy is the backend's system setting `Auth.MfaPolicy` (`/api/v1/systemsettings/mfa-policy`: read, write and the sandbox's `POST .../evaluate` need `SystemAdministration`; `GET .../me` tells any signed-in user what it means for their own session roles). Rules name roles by display name (`SystemAdministrator`) or id (`system_admin`); both match the session's role id. With several matching rules the strictest threshold applies, and an unknown or missing role gets the strictest role rule (fail closed). Group rules do not apply to `me`: the session has no directory-group claims. The web app keeps no copy (the BFF's in-memory store and its unguarded `/api/system/mfa-policy` reads were removed, review ssr-bff 4.1 / 4.9). Today it runs only on request: no middleware applies it to protected mutations, and nothing answers HTTP 403 / `MFA_CHALLENGE_REQUIRED` yet (not implemented). TOTP enrollment (`server/utils/userMfaStore.ts`) is stored in the auth schema (Drizzle migration `0008_mfa_enrollment`):

* `auth.mfa_enrollment`: one row per user. The secret is AES-256-GCM ciphertext (`server/utils/fieldEncryption.ts`; key derived with HKDF from `HEIMDALL_ENCRYPTION_KEY`, authenticated against the user id). Without the variable only development and test runs fall back to the development key; any other `NODE_ENV` fails closed. A setup in progress is kept in the `pending_*` columns for 15 minutes and does not disturb an active enrollment until verified.
* `auth.mfa_backup_code`: ten one-time codes per issue, stored as HMAC-SHA-256 digests (keyed, bound to the user), so they are shown only at setup and on regeneration. A code is consumed by one conditional `UPDATE` and cannot be used twice.
* A TOTP code is accepted once: the matched time step is stored and that step and earlier ones are refused (replay).
* The backend's code never reads the two tables. The database enforces this only partly: the web server connects as `nuxt_frontend` in production and staging (read and write on the `auth` schema, nothing else; `infra/database/frontend-role.sh` in production), but the backend's own connection (`POSTGRES_USER` in production, `ef_admin` in dev and staging) can read the whole `auth` schema, since it checks sessions against `auth.session` and `auth.user`. Rows are deleted with the user (foreign key cascade).

The `/api/user/mfa/*` routes act on the session user only (`server/utils/mfaCaller.ts`); a challenge needs a valid TOTP or backup code of an enrolled user, with no bypass code in any environment. Enabling, disabling, regenerating backup codes and using one are written to `auth.auth_events` (types `mfa.enabled`, `mfa.disabled`, `mfa.backup_codes_regenerated`, `mfa.backup_code_used`). Better-Auth Studio only knows its own event types, so its provider (`studioEventsProviderFor` in `server/utils/studioEventsProvider.ts`) shows these as `user.updated` / `user.logged_in` with the original message and `metadata.heimdallEventType`, and leaves other unknown types out; the stored rows keep their types. Wrong codes on `challenge`, `verify` and `disable` are limited (`server/utils/mfaAttemptGuard.ts`, sliding window over `server/utils/attemptRateLimiter.ts`): 5 failures per account and 20 per client address within 15 minutes, then HTTP 429 with `Retry-After` (a correct code clears the account's count). The client address is the one the sign-in limit uses (`forwardedFor.ts` `trustedClientAddress`, 13.5): the socket peer, or behind a proxy listed in `HEIMDALL_TRUSTED_PROXIES` the client that proxy forwarded, so users behind one reverse proxy do not share a budget; `X-Forwarded-For` from any other peer is not trusted. The limiter is in-memory per Nitro process. Disabling an enabled enrollment needs a current TOTP or an unused backup code (`POST /api/user/mfa/disable` with `code`); an unfinished setup is discarded without one.

---

## 9. PKI: Trust Store, Certificates and Identity Mapping

Transport overview: agents talk **MQTT 5 + protobuf** to the backend's embedded broker. With a device certificate
they use the TLS listener (8883, mutual TLS, identity from the certificate's `urn:heimdall:machine:` URI); during the
migration others still authenticate with the agent key on plain TCP 1883 (`HEIMDALL_AGENT_KEY` as MQTT password, user
name `heimdall_agent:{machineIdentifier}`), section 4 item 5. Commands are signed (section 4). There is **no gRPC**.
Client certificates are also used for kiosk terminals (mTLS terminated at the reverse proxy) and for plugin signatures
(section 11).

```mermaid
flowchart LR
  Agent[Edge agent] -- "MQTT 5 + protobuf, agent key" --> Broker[(Backend embedded broker)]
  Kiosk[Kiosk workstation<br/>computer certificate] -- "HTTPS + mTLS" --> Proxy[TLS reverse proxy]
  Proxy -- "X-Client-Cert (URL-encoded PEM)" --> BFF[Nuxt BFF]
  BFF -- "POST /api/v1/pki/workstation-identity" --> PKI[Backend PKI<br/>trusted_ca_certificates]
  Admin[Admin / engineer<br/>user certificate] -- "signed plugin upload" --> PKI
```

**Trust store** (`backend.trusted_ca_certificates`, one place of truth; the BFF `/api/pki/*` routes proxy
to it). Each CA certificate has a source and a status:

| Source | Meaning |
| --- | --- |
| `heimdall-self-signed` | Heimdall's own root (created on first use, RSA-4096, key encrypted at rest with `HEIMDALL_ENCRYPTION_KEY`) |
| `heimdall-subordinate` | Heimdall's CA signed by an AD / enterprise CA: `POST root-ca/subordinate/csr` returns a CSR, `POST root-ca/subordinate/complete` imports the signed certificate + chain (validated: key match, CA flag, chain) |
| `ad` | AD CS chain imported by an admin (`POST trust-store/import`, or the chain of a subordinate) |
| `imported` | any other CA certificate |

Statuses: `Active` and `Superseded` are trusted (only the active Heimdall CA issues), `Disabled` and
`PendingSignature` are not. `DELETE trust-store/{id}` removes a CA (and a Heimdall CA's key; a pending subordinate CSR too), never the active Heimdall CA (`409`: replace it first). Endpoints live under `/api/v1/certificatemanagement` (policy `ItAdministration`);
Trust-store and Heimdall CA writes (`root-ca/import|self-signed|subordinate/*`, `trust-store/import|disable|enable|delete`) additionally require `SystemAdministration`: the trust store is global, so a tenant IT administrator can read it but not change trust for other tenants. `GET trust-bundle` (anonymous, public CA certificates) gives agents their `TrustedCaCertificatesPem`. **Distribution** (`TrustBundleDistributor`): every trust-store change (import, disable, enable, delete, a new self-signed root, a completed subordinate CA) queues a signed `SET_MASTER_POLICY` carrying only `{ TrustedCaCertificatesPem }` for every organization's agents (the trust store is global); the agent merges it into its configuration (other settings unchanged). An undelivered earlier bundle command is replaced, client PCs without a machine identifier are skipped, an empty trust store is never pushed, and without a signing key the change is only logged. `POST trust-bundle/push` `{ organizationId?, allOrganizations? }` (`ItAdministration`) pushes on demand, scoped like the master policy push: tenant IT administrators reach their own organization's agents, platform administrators choose an organization (default: active) or all; answers `{ dispatchedCount, skippedCount, replacedCount, organizationId, bundleSha256 }`, `503` without a signer, `409` with an empty trust store. Chosen over adding the bundle to the agent's registration answer because the command path is already signed, bound to the machine, replay-protected and reaches running agents without a re-registration.
Administration UI: `/dashboard/admin/pki` (IT administrators) shows the active Heimdall CA (validity,
thumbprint, CA certificate and trust bundle download), creates a new self-signed root or runs the
subordinate CSR flow (generate CSR → sign at the enterprise CA → import signed certificate + chain),
lists / imports / disables / re-enables trusted CAs (the active Heimdall CA cannot be disabled from the UI),
and issues (user / computer, optionally from a CSR; a generated key is shown once as PKCS#12) and revokes
certificates.

**Revocation** (`CertificateRevocationService`): `POST {id}/revoke` `{ reason? }` (RFC 5280 name, default
`Unspecified`) records `revoked_at`, `revocation_reason` and `revoked_by` (the administrator; a repeated revoke changes only the reason) in `client_certificates`. Relying parties outside the backend
read the status anonymously: `GET crl?ca=&format=pem` is the CRL of the active Heimdall CA (or of a superseded one by
thumbprint), signed by that CA, valid 7 days, CRL number = milliseconds since the epoch; `POST ocsp`
(`application/ocsp-request`) and `GET ocsp/{base64}` form a minimal OCSP responder (RFC 6960, lightweight RFC 5019
profile): answers are signed by the issuing CA itself (responder id = key hash), valid 1 hour, `good` / `revoked`
(time and reason) / `unknown` from the registry, `unauthorized` for a non-Heimdall issuer; request nonces are not echoed.
Both are cached 5 minutes per process, and a revocation in the same process clears the cache at once (other backend
instances catch up within 5 minutes). With `HEIMDALL_PKI_PUBLIC_URL` set, newly issued certificates carry a CRL
distribution point (`{url}/api/v1/certificatemanagement/crl?ca=<thumbprint>`) and an OCSP URL (authority information
access). When that URL is the web app's origin, the BFF serves exactly these anonymous paths (`GET /api/v1/certificatemanagement/crl`, `POST .../ocsp`, `GET .../ocsp/{base64}`; listed in `PUBLIC_API_ROUTES`) and forwards them to the backend without any caller credentials (`server/utils/pkiPublicProxy.ts`; the OCSP GET path must be base64, a POST at most 64 kB); the PKI page links the CRL (DER / PEM) and revokes with an RFC 5280 reason (`{ reason }`: `KeyCompromise`, `Superseded`, `CessationOfOperation` ...), shown with the revocation time and who revoked it on revoked rows (each certificate also shows its organisation). The trust store table removes a CA for platform administrators (`DELETE /api/pki/trust-store/{id}` → backend `DELETE certificatemanagement/trust-store/{id}`, SystemAdministration; 409 for the active Heimdall CA) and says that every trust-store change pushes the new bundle to agents; the manual re-push uses the backend's `POST certificatemanagement/trust-bundle/push` (`{ organizationId? | allOrganizations? }`, ItAdministration; tenants their own organisation only; 503 without a signing key, 409 for an empty trust store) instead of the master-policy route. Global OU certificate rules (no organisation) show as "Global" and read-only to tenants. Verified against OpenSSL (`openssl crl`,
`openssl verify -crl_check`, `openssl ocsp -respin`).

**Issuance** (`POST issue`, OU sync, `generate`): user and computer certificates from the active Heimdall CA,
or from AD CS auto-enrolment with the same conventions:

* users: SAN `otherName` UPN (1.3.6.1.4.1.311.20.2.3) and/or `rfc822Name` e-mail; EKU clientAuth + codeSigning;
* computers: SAN `dNSName` = hostname (or FQDN) and URI `urn:heimdall:machine:<machine identifier>`; EKU clientAuth + serverAuth.
  The `dNSName` is always an RFC 1123 host name (letters, digits and hyphens in dot-separated labels; no wildcard, no
  underscore) and the common name has no `*`, for every caller including platform administrators (400 otherwise;
  security review r10 A3-2). The same host-name rule (`HostNames`) applies wherever a host name enters: client PC
  create and update, the Active Directory import, and agent reports (an agent-reported value that is no host name is
  stored as none).
  `heimdall-server` is reserved for the server's own countersigning certificate.

A tenant IT administrator gets a user certificate only for a member of the organisation (every UPN and e-mail it carries is a member's e-mail; security review r9 D-3) and a computer certificate only for one of the organisation's own client PCs: its host
name (or an FQDN whose first label it is, when that host name is a single label) and / or its machine identifier, with the common name one of those. Platform
host names are never issued to a tenant (400): `HEIMDALL_PLATFORM_HOSTNAMES`, the `HEIMDALL_PKI_PUBLIC_URL` host and a
non-loopback `MQTT_BROKER_HOST` / `Mqtt:BrokerHost`, so no tenant can pose as the broker or the backend with a
Heimdall certificate. Platform administrators are not restricted (they issue the broker's certificate); OU
auto-enrolment skips client PCs a tenant may not enrol. Only a computer certificate is bound to a client PC (its
thumbprint becomes the PC's registered workstation identity): `clientPcId` on a user certificate is refused (400) for
every caller, and a tenant names only its own organisation's PCs (`issue`, `generate`: 404 for a shared PC; OU sync
leaves shared PCs alone), so no tenant can rebind a shared kiosk's identity (security review r9 D-1).

Without a CSR the generated key is returned once as PKCS#12 and not stored.

**Validation** (`PkiService.ValidateAsync`, BCL `X509Chain` with a custom root trust store, no AIA downloads):
validity, chain to a trusted CA, end-entity only. Revocation: Heimdall-issued certificates must be in
`client_certificates` and not `Revoked` (unknown ones fail closed). For AD-issued certificates CRL/OCSP is
**best effort**: `Heimdall:Pki:ExternalRevocationMode=Online` enables it (unreachable CRL = warning);
the default `NoCheck` is a documented gap, reported as a warning.

**Identity mapping**: a user certificate maps to the Better-Auth user whose e-mail equals the UPN or the
e-mail SAN (for a CA bound to an organisation, below, and for a certificate a tenant issued: only a member of that organisation). A Heimdall-issued computer certificate maps to a ClientPc of its issuing organisation (a platform-issued one: any ClientPc; a
tenant-issued one never to a PC without an organisation) by machine URI, else DNS name = hostname (full or first label),
else the registered `certificate_thumbprint`, which maps only a certificate with the serverAuth EKU (the computer
profile; a user certificate is never a workstation identity). A certificate of an external CA (AD or imported) maps only by exact, unambiguous
evidence: the registered thumbprint, else the machine URI, else a `dNSName` equal to the whole host name (no
first-label match); evidence that matches more than one ClientPc, of any organisations, maps nothing.

**CA organisation binding** (`trusted_ca_certificates.organization_id`): a system administrator imports an external
(AD or imported) CA for one organisation (`POST certificatemanagement/trust-store/import` with `organizationId`) or binds
a stored one (`PUT trust-store/{id}/organization`, audited as `TrustedCaOrganizationChanged`). A certificate whose chain
runs through a CA bound to an organisation (any CA of the chain that is in the trust store) authenticates and maps only
inside it: computer certificates map only to that organisation's client PCs (never to one without an organisation) and
user certificates only to its members (so its CA cannot vouch for another organisation's engineer signing a plugin).
A chain through CAs bound to different organisations is not trusted (`UntrustedIssuer`). An external CA without an
organisation is a platform CA: it vouches for host names in every organisation, with the exact, unambiguous rules above;
rows imported before the binding existed are platform CAs until bound. Heimdall's own CAs always keep their platform role
(binding them is refused); their certificates are bound per certificate through the registry. **Limitation**: a platform
external CA still lets whoever may enrol a certificate with a chosen `dNSName` or URI SAN claim a unique host name of
another organisation's controller: bind each tenant's CA to its organisation, trust platform external CAs only where
you control enrolment (SAN supply), or give kiosks Heimdall-issued certificates. The trust bundle pushed to agents stays
one bundle for every organisation (agents accept only Heimdall-issued countersigners and brokers from it).

### 9.1 Kiosk terminals

`/api/terminal/*` accepts, in this order: a workstation token from `HEIMDALL_TERMINAL_TOKENS` (documented
fallback; sent in the `X-Terminal-Token` header, never as a `?token=` query parameter, which only explicit dev
mode reads, because request lines end up in proxy access logs), a signed-in session (Better-Auth or the dev SSO simulation), the workstation certificate, and
in dev / demo builds (`__HEIMDALL_DEV__`, section 3.5) with `HEIMDALL_ENABLE_DEV=true` (never with
`NODE_ENV=production`, logged at startup) no authentication at all; `HEIMDALL_TERMINAL_DEV_BYPASS=false` turns that last step off while the other dev
features stay on.

Workstation kiosks are station-bound whichever way they authenticate. A certificate kiosk may open only
the stations the backend lists for its controller; a token kiosk only the stations bound to its ClientPc.
Each `HEIMDALL_TERMINAL_TOKENS` entry (comma-separated) is `<token>@<clientPcId>` — token at least 16
characters, the workstation's ClientPc GUID; the BFF asks the backend for that ClientPc's bound stations
(`POST /api/v1/pki/workstation-identity { clientPcId }`, BFF service key, cached a minute). The older
`<token>@<clientPcId>:<stationKey>|<stationKey>` form (station GUIDs or custom identifiers) still pins the
stations in the entry. Entries without a ClientPc are ignored (warned once): an unbound token used to open
every station and read that organisation's tickets. Other stations answer 403. Operator sessions are
scoped by the backend's tenant rules instead.

A workstation kiosk reads its station from the backend's kiosk view, `GET /api/v1/terminal/stations/{key}`
with the BFF service key and the workstation identity (`?clientPcId=` for a token kiosk; the verified
certificate, URL-encoded PEM, in `X-Heimdall-Workstation-Certificate` for a certificate kiosk). The backend
answers only for stations bound to that workstation, so kiosks see backend-only machines and the station's
newest tickets; the BFF cache adds descriptions and comments where it has them and answers alone only while
the backend is unreachable.

```mermaid
sequenceDiagram
  participant K as Kiosk (computer cert)
  participant P as Reverse proxy (mTLS)
  participant B as BFF
  participant A as Backend PKI
  K->>P: TLS client certificate
  P->>B: GET /api/terminal/machine/LINE-03-OP010 + X-Client-Cert
  B->>B: HEIMDALL_TRUST_CLIENT_CERT_HEADER=true and peer in HEIMDALL_TRUSTED_PROXIES?
  B->>A: POST /api/v1/pki/workstation-identity (X-Heimdall-Service-Key)
  A-->>B: valid, ClientPc, stations bound in StationControllers
  B-->>K: 200 for bound stations, 403 otherwise (401 if invalid)
  K->>B: POST /api/terminal/ticket
  B->>A: POST /api/v1/terminal/tickets (X-Heimdall-Service-Key, certificate PEM or verified clientPcId)
  A-->>B: 201 ticket (403 for a station not bound to the workstation)
```

Both backend endpoints are BFF-only: they require `HEIMDALL_BFF_SERVICE_KEY` (at least 32 characters) in
`X-Heimdall-Service-Key` and answer 503 outside Development / Test while it is unset (Development / Test
without a key: open). `workstation-identity` used to be anonymous and told any holder of a valid certificate
which stations it is bound to. `terminal/tickets` re-validates a forwarded certificate against the trust
store; for token-authenticated kiosks the BFF passes the client PC it verified. Tickets are created by the
backend (priority Low-Critical, SLA due date, organization of the station, `originatorType`
`TerminalKiosk`, creator `terminal:{hostname}`), so kiosk tickets are no longer BFF-local. The BFF sends
the service key (`bffServiceKeyHeaders()`) on exactly three backend calls: these two and the kiosk station view
`GET /api/v1/terminal/stations/{key}` (with the workstation identity, see above). A leaked service key therefore
opens workstation identity lookups, kiosk tickets and the station view of any station bound to a named client PC
(the backend also accepts it on `POST /api/v1/tickets/machine-raised`, which the BFF no longer calls). For kiosk tickets the BFF
passes backend refusals through (403 unbound station, 401 invalid certificate) and answers 502 when the
backend is unreachable instead of keeping a local copy. An operator-session kiosk creates the ticket as the operator
(`POST /api/v1/tickets`); the dev token / dev bypass (dev builds only) create it the same way without credentials, i.e. as the backend's development administrator, which exists only in Development.

The proxy must verify the client certificate against the same CAs and overwrite the header
(nginx: `proxy_set_header X-Client-Cert $ssl_client_escaped_cert;`). The header name is configurable
(`HEIMDALL_CLIENT_CERT_HEADER`).

### 9.1a Remote-desktop gateway (noVNC relay)

Controllers on OT VLANs need not expose their VNC / websockify port to operator workstations: with
`HEIMDALL_REMOTE_DESKTOP_GATEWAY=true` the web UI opens noVNC against the BFF
(`wss://<web UI>/api/remote-desktop/{controllerId}`, `server/api/remote-desktop/[controllerId].ts`) and the BFF
relays the frames unchanged to the controller's websockify endpoint. Only the BFF host needs a route into the
OT network.

* **No open proxy.** The browser names a controller id (GUID) only. On the WebSocket upgrade the BFF resolves
  that controller's registered endpoint from the backend **as the caller** (`GET /api/v1/ClientPc/{id}/remote-access`:
  404 for another organisation's or an unknown controller, none linked = refused) and connects to that endpoint
  only when the target policy below allows it; host-less endpoints mean the BFF host
  (`HEIMDALL_REMOTE_DESKTOP_DEFAULT_HOST`, default `127.0.0.1`). Endpoints are registered by endpoint managers
  (`PUT .../remote-access/vnc`, `EndpointConfigManagement`) of the controller's organisation; a controller without an
  organisation (shared, e.g. auto-registered) is changed only by platform administrators (tenant callers get 403, like
  for `PUT` / `DELETE /api/v1/ClientPc/{id}`). The endpoint alone is not trusted.
* **From where.** Only the web UI's own pages: the upgrade's `Origin` must be `BETTER_AUTH_URL`'s origin or name
  the host the request was sent to (`Host` / `X-Forwarded-Host`), else 403. The session cookie alone is not enough,
  because a browser sends it with a WebSocket handshake from any page of the same site (cross-site WebSocket
  hijacking).
* **Controllers without an organisation (fail closed).** An auto-registered, unassigned controller may belong to any
  organisation, so only `SystemAdministration` opens remote sessions to it or runs commands on it
  (`OrganizationlessClientPcControl`): `GET /api/v1/ClientPc/{id}/remote-access` answers 403 to everyone else, so neither
  the dashboard's direct view nor this gateway (403 on the upgrade, and the next minute's re-authorization closes an open
  relay) connects; agent commands (`AgentCommand`, 403), diagnostic snapshots (403) and plugin pushes (refused) to it
  are refused the same way. Tenants are refused, and so are platform-wide roles without system administration (the
  plant director). A system administrator assigns the controller to its organisation
  (`PUT /api/v1/ClientPc/{id}/organization`), after which the organisation's own rules apply.
* **Who.** A signed-in session with `RemoteExecution`; refusals are HTTP 401 / 403 / 404 on the upgrade. The
  rule holds for the whole session, not only at connection time: every minute the open relay is authorized again
  with the session it was opened with (read from the database, not refreshed by the check), and a revoked or
  expired session, a lost `RemoteExecution`, a controller the user no longer sees or a changed endpoint closes it
  (1008). A relay ends after `HEIMDALL_REMOTE_DESKTOP_MAX_SESSION_MINUTES` (default 480) in any case.
* **Where (fail closed).** Without `HEIMDALL_REMOTE_DESKTOP_ALLOWED_TARGETS` the relay connects only to the
  controller's own reported address (its IP address or host name from `GET .../remote-access`); an endpoint that
  names any other host is refused. With the variable set (host names, IP addresses, IPv4 CIDRs), only listed hosts
  and addresses in listed networks are reached. Loopback, link-local and the BFF host's own addresses are refused
  unless an entry names them exactly (`127.0.0.1`, not a network that contains them), also when a host name resolves
  to one; a host name that is not listed by name is resolved and a `ws://` relay connects to the checked address.
  Who sets that address: for a controller with a reporting agent (a machine identifier and at least one report) its
  agent does (the reported IP address is stored only when it is an address literal); `PUT /api/v1/ClientPc/{id}`
  changes its host name only for `SystemAdministration` (403 otherwise). For an agentless controller endpoint managers
  type it in (`POST` / `PUT ClientPc`), and only an IP address or a host name is accepted (400). Limit: the address is
  only as trustworthy as the agent's reports and those endpoint managers; deployments with several tenants on one OT
  network should list the networks or gateway hosts explicitly.
* **Limits and audit.** At most 4 relays per user and 64 per BFF process; a relay whose viewer stops answering
  pings, or that carries no frame for `HEIMDALL_REMOTE_DESKTOP_IDLE_MINUTES` (default 15), is closed so dead
  connections free their slots; messages and buffers are bounded. Opening (user, controller, target) and closing
  are logged. The gateway is off by default; without it the viewer connects straight to the endpoint
  as before.

### 9.2 OU rules

OU certificate rules (`ou_certificate_rules`) issue computer certificates for ClientPcs in matching AD OUs
(`POST sync-ou-certificates`) from the Heimdall CA with the conventions above. A rule without `organization_id` is
global (seeded examples, platform administrators); tenant IT administrators add rules for their organization, which
take precedence over a global rule for the same OU, and get 403 when changing a global rule.

---

## 10. Entra ID & Active Directory Security Group Claims Governance

Heimdall integrates enterprise identity providers with Better-Auth multi-tenancy:

* **Directory Claims Extraction**: Evaluates incoming Entra ID GUIDs and on-prem Active Directory Distinguished Names (`CN=...,OU=Groups,DC=factory,DC=corp`).
* **Dynamic Organization Provisioning**: Auto-provisions tenant organizations in PostgreSQL (`auth.organization`) and enrolls users with calculated roles (`owner`, `admin`, `member`) via `server/utils/securityGroupOrgSync.ts`.
* **Claims Evaluation Sandbox**: Allows administrators to simulate directory claim payloads and inspect resolved tenant memberships directly in the UI (`/dashboard/security-groups`). Shown with the simulation flag, in dev builds only (section 3.5).
* **Account creation**: by invitation only. The BFF's account gate (`databaseHooks.user.create.before` in `server/utils/auth.ts`, rules in `server/utils/invitationRules.ts`) classifies every path that would create a user: e-mail sign-up needs the one-time link token of a pending invitation for that address; single sign-on needs either the organisation's own single-tenant Entra directory or a pending invitation for the provider-verified address; `/api/auth/admin/create-user` stays with user administrators (`adminGuard.ts`); server-side seeding exists only in dev builds with dev features on; everything else is refused. Invitations (`auth.invitation`, token stored as SHA-256) are issued by organisation managers and platform administrators, never by the plant director, and carry the organisation, the member role and the account role, which is never above what the inviter may assign (`canGrantRole`). Tests: `InvitationSignup.test.ts`.
* **Organisation membership by consent** (security review r10 E3): an existing account joins an organisation only by accepting an invitation issued for its own address (`POST /api/invitations/{token}/accept`, signed in, single use); `POST /api/organizations/{id}/members` adds an existing account directly only for the organisation administrators (platform administrators, plant director) and answers everyone else one 403 whether or not the address has an account. The "own members only" rules (user certificates, skills, automation membership sync) can therefore no longer be satisfied by pulling another tenant's account into an organisation. An invitation for an existing account never changes its role. Tests: `MembershipByInvitation.test.ts`.
* **SSO simulation (development only)**: `POST /api/auth/sso/simulate` signs a plant-dataset user in without Entra ID. Exists only in dev builds (`__HEIMDALL_DEV__`, section 3.5), and there only with `HEIMDALL_ENABLE_DEV=true` and never under `NODE_ENV=production`. It issues a regular signed Better-Auth session through a server-only Better-Auth endpoint (`server/dev/ssoSimulationPlugin.ts`), so `/api/auth/admin/*`, sign-out and every BFF guard treat it like any other sign-in; no unsigned `sso_` tokens are accepted anywhere.
* **Outside IT automation keys** (`backend.automation_api_keys`, `AutomationApiKeyService`): IT administrators create keys for their active organization (platform administrators also for none) through `api/v1/automation-api-keys`; only the SHA-256 hash and a display prefix are stored, the raw `hmd_auto_...` key (192 random bits) is returned once. Keys carry explicit scopes (`security_groups:read|write|evaluate`, `tickets:create`; default read + evaluate, no wildcard), an optional expiry, `lastUsedAt` (written at most once a minute) and are revoked, not deleted. The `AutomationApiKey` authentication scheme (`X-Api-Key` or `Authorization: Bearer hmd_auto_...`) grants no role, only scope claims; it is accepted solely by the `Automation*` policies on `api/v1/automation/security-groups/*`, and a key bound to an organization sees and changes only that organization's mappings. The session scheme ignores such keys, so they never fall through to the Development administrator. Mappings record their provenance (`source_ticket_id`, `source_system`, `requested_by`, `approved_by`, `reason`) and every change is audited; neither automation nor a tenant IT administrator can map a group to a platform-administration role, and a tenant IT administrator or an organisation's key maps only to roles below IT and engineering administration (`SecurityGroupMappingRules.PlatformOnlyRoles`, review r9 C-1). An organisation (tenant IT administrator or organisation key) maps only directory groups it already maps; the first mapping of a group for an organisation is made in the platform scope, because a directory group cannot be attributed to an organisation (security review r10 A3-7). At first SSO sign-in the BFF takes the account's (global) role from organisation mappings only when all matching ones are of one organisation (`directoryRoleMapping.ts`). `DynamicSecurityGroupClaimsTransformer` would still add the role of any organisation's matching mapping for a principal carrying `groups` / `roles` / `wids` claims; no authentication scheme produces such claims today (dead path), and it must get the single-organisation rule before one does. With `security_groups:write` a key can also sync a user's organization memberships (`POST api/v1/automation/security-groups/sync`): additive `member` enrolment in the organizations its visible mappings assign to the user's groups, never via a platform-administration mapping, audited with the ticket reference; a key bound to an organization acts only on accounts without an organization or already of its own (others answer like unknown users, review r9 C-10). The older `HEIMDALL_AUTOMATION_API_KEYS` environment keys (which authenticated as a system administrator) are removed: any other `hmd_` value in `X-Api-Key` / `X-Extension-Key` is refused with 401, and start-up logs a warning when the variable is still set.
* **Tenant scope outside the request context**: `TenantScopeMiddleware` scopes only the request's `AppDbContext`. Request code that creates a context through `IDbContextFactory` uses `CreateTenantScopedDbContextAsync(HttpContext)` (certificate management) or filters explicitly (agent commands, security group mappings, the SignalR hub); raw SQL repeats the organization predicate (`AssetRepository.GetSearchKeysAsync`) Report exports (`ReportExportService`) and the Copia asset update use the request's scope through `IHttpContextAccessor`; Copia pending syncs belong to an organisation (the tenant caller's, else the device's machine organisation), are listed, read and authorised only within it (organisation-less ones by platform administrators only) and are bounded (200 per organisation, 2000 in total); the singletons that open their own DI scope (`LuaAutomationService`, `PluginService`) set the scope context's `CurrentOrganizationId` from the calling request, so a tenant's Lua runs (`lua/execute`, `scripts/{id}/run`, `ui-extensions/{id}/invoke`, `telemetry/evaluate`, `sla/evaluate`) and plugin pushes reach only its own rows. **Lua scripts belong to an organisation** (`lua_scripts.organization_id`, migration `LuaScriptOrganization`; existing scripts became global = platform-owned): a tenant user lists, reads and runs its organisation's scripts and the global ones, creates scripts only for its organisation (a user without one cannot) and gets 403 when changing or deleting a global script; platform administrators manage all and may create a script for an organisation. Trigger runs without a request (TelemetryChange on ingestion, SLA evaluation by a platform administrator) execute each script in its owner's scope: an ingested sample of a station triggers only that station's organisation's scripts (in that organisation's scope) and the global ones (platform scope); scripts of other organisations never see it. `AppDbContext.EnforceWriteScope` holds those runs to their owner's rows: an organisation's script writes only its organisation's rows, a global script only rows without an organisation (a `WriteScopeViolationException` fails the run); tickets a script creates get its scope's organisation, except that a ticket on a station of an organisation always belongs to the station's organisation: a global script's ticket on such a station is filed there (the run-as user needs `tickets.write` for that organisation; only that one row is written outside the platform write scope), and `POST tickets` by an unscoped caller (platform administrator, the development kiosk) takes the station's organisation too, refusing a body organisation that is not the station's (review r10, finding 1: such tickets used to be stored without one, shown to every tenant and numbered from the shared counter, repeating the organisation's ticket numbers). A tenant's `telemetry/evaluate` / `sla/evaluate` runs only its own and the global scripts, in its scope with the same write rule (`telemetry/evaluate` only for its own organisation's stations); runs a tenant starts directly (`scripts/{id}/run`, dry or real, `lua/execute`, `ui-extensions/{id}/invoke`) are write-scoped to the caller's organisation as well, whatever the script's owner (security review r9 D-2: a global script's plant-wide run-as user no longer lends a tenant's UI action its rights on shared rows), and the plant-data provider refuses an out-of-scope write as a missing right before `SaveChanges` would; UI extensions are listed and invoked only within the owner's organisation (global ones for everyone), and the Lua telemetry ring buffer answers a scoped script only for machines its scope can see. Catalogues are organisation-owned (`TenantWriteScope`, migration `CatalogueOrganization`): delegation recipes, component recipes (code unique per owner), technician rules and shift absences carry `organization_id` with the shared-row filter; a tenant creates them only for its own organisation (server-assigned id and owner, no creation without an organisation), and changing or deleting a global row (or a global personnel group) is platform-only (`TenantWriteDeniedException`, answered 403 by `TenantWriteDeniedExceptionFilter`). Stations follow the same rule on every write path (security review r9 B-1): a station without an organisation is read by every tenant and changed only in the platform scope (edit, status, decommission, sub-stations and parent links on both ends, 3D model, component-telemetry bindings, part assignment; `StationRepository`, `StationModelController`, `ComponentTelemetryController`, `ComponentInventoryBridge`). A station-controller binding needs write access to both ends (B-3): a tenant neither binds nor unbinds a shared client PC to its stations, nor a shared station to its PCs, so a shared kiosk never starts serving one organisation's station. A recipe references only visible personnel and machine groups, and personnel resolution for a machine (including machine-raised tickets, which run unscoped) considers only that machine's organisation's and global recipes, rules and groups. Rows without an organization of their own are scoped through their parent: diagnostic snapshots through their client PC, machine components and part history through their machine, delegation bindings through their machine. Ticket and technician-rule bodies never create user accounts: an unknown `assignedTo` (`POST tickets`) or `technicianId` / `backupTechnicianId` (`POST Technician/rules`) is a 400; `auth.user` rows come only from sign-in and user administration. Who may dedicate whom through a technician rule is checked by the backend from the caller's roles (`DedicationGovernance`: technicians, engineers and the roles below them only themselves, shift leaders only technicians and not to a technology, group leaders and lead engineers anyone but management; API reference, `POST /api/v1/Technician/rules`), and the rule body carries no `assignedByRole`. Request bodies bound to entities never carry tenant or navigation graphs: tickets (`POST tickets`: the caller's organization and the caller as `createdBy`, no nested machines / client PCs / comments, server-allocated ticket number; every link on create and update must be visible, else 400), inventory items (`POST Inventory`: bound to `InventoryItemCreateDto`, the intake fields only, no children, parent / machine / client PC links, nested reference objects, metadata or equipment status; the tenant caller's organization; a tenant user without an organization gets 403) and client PCs (`POST ClientPc`: descriptive fields only, no certificate thumbprint or queued commands). A Heimdall-issued computer certificate maps only to client PCs of its issuing organization (registry `organization_id`; platform-issued ones to any), so a tenant IT administrator cannot mint a kiosk identity for another tenant's controller by naming its host name or machine identifier. Security group mappings are scoped as well: a tenant IT administrator lists, creates, changes and deletes only mappings of the active organization (a mapping's organization becomes the `OrgId` of the group's members), platform administrators all. Their session writes record the signed-in administrator as requester and approver (body values are ignored); only automation keys bring the requester and approver of their ticketing system. Client certificates carry `organization_id` (the client PC's organization, else the issuing caller's; migration `TenantScopedCertificatesOuGovernanceTemplateCodes` backfills it from the client PC, and for user certificates from the single organization of the user whose e-mail is the common name): tenant callers see and revoke only their organization's certificates; organization-less ones (the server's countersigning certificate, issuance by platform administrators) are platform certificates hidden from tenants, and a caller without an active organization cannot issue. OU certificate rules and AD OU approvals (`ad_ou_governances`) are global when they have no organization (platform administrators) and tenant-owned otherwise: tenants see global plus their own, change only their own, and their own take precedence; AD discovery marks hosts as already imported only against the caller's client PCs, and host import creates and updates only the caller's client PCs. Generic template codes are unique per organization: a tenant's code check consults its own and the global templates, never other tenants'. Shared task-board tasks (no organisation) are read and commented on by every tenant and changed (edit, move, delete, blockers) only in the platform scope (403 for tenants); on them a tenant's comment moderators moderate only comments of their own organisation's members.

---

## 11. Plugin Signing (user signature + server countersignature)

Plugin endpoints (`/api/v1/plugin`: list, inspect, register and countersign, push, delete) require the `PluginManagement` policy:
`EndpointConfigManagement` without the plant director, so a plant director configures endpoints but cannot distribute
plugin code (`PLUGIN_CONTROL` and `UPDATE_CONFIG` stay under `EndpointConfigManagement`). Registered packages are stored in
`plugin_packages` with the SHA-256 of the stored bundle; a row altered outside Heimdall is refused when it is loaded,
and the agent verifies both signatures again before installing. Outside dev mode a plugin
is installed only when it carries two valid signatures:

```mermaid
sequenceDiagram
  participant U as Engineer (user certificate)
  participant S as Backend
  participant G as Agent
  U->>U: sign SHA-256(package.json): scripts/sign-plugin.sh or Sign-HeimdallPlugin.ps1
  U->>S: POST /api/v1/plugin/signed {packageBase64, signature}
  S->>S: hash matches, signature verifies, chain to trusted CA, not revoked, certificate maps to the caller
  S->>S: countersign SHA-256(format, package hash, user signature) with the server certificate
  S->>G: INSTALL_PLUGIN (command signed with the server key, section 4)
  G->>G: verify both signatures and chains against TrustedCaCertificatesPem, files equal the signed package
```

* **Envelope** (detached JSON, no CMS): `format` (`heimdall-plugin-signature/v1` or `heimdall-plugin-countersignature/v1`),
  `algorithm` (`RSA-PKCS1-SHA256` or `ECDSA-SHA256`; DER or P1363), `packageSha256`, `certificateChainPem`
  (signer first, root left out), `signature` (Base64), `signedAt`.
* **Server certificate**: issued by the Heimdall CA on first use (`urn:heimdall:machine:heimdall-server`, key
  encrypted in `client_certificates`); agents require that URI on the countersigner and an issuer the trust bundle
  marks as the Heimdall CA. The backend's bundle (`GET certificatemanagement/trust-bundle`, the pushes) writes a
  `Heimdall-Trust-Source: <source>` line before each certificate (RFC 7468 explanatory text that other PEM readers
  skip); `heimdall-self-signed` and `heimdall-subordinate` mark Heimdall's CA, so a `heimdall-server` certificate an AD
  or imported CA issued is not accepted as the countersigner.
* **Agent**: `PluginManager.VerifyDoubleSignature` checks both chains against `AgentConfig.TrustedCaCertificatesPem`
  (from `GET /api/v1/certificatemanagement/trust-bundle`) and takes manifest and files from the signed package, at
  install and at every load of a stored bundle. A bundle without the `Heimdall-Trust-Source` marks (written by hand or
  before them) makes the agent refuse new plugins with a reason that says to push the bundle; plugins installed earlier
  keep loading, with a warning, until the marked bundle arrives. Unsigned or single-signed plugins are rejected outside
  plugin dev mode, which exists only in dev builds (`PluginDevMode`, section 3.5): there it applies in the Development
  and Test environments, or with the local `AllowUnsignedPlugins` switch in any environment but Production (installed
  as sandboxed). Release builds and every Production agent require both signatures, and so does a Staging agent of a
  dev build without the switch. The legacy single signature (the command key over the payload hash, checked against
  `ServerPublicKey`) counts only in dev mode. Revocation is checked by the backend at upload time; agents do not check
  CRLs.
* **Dev only**: `POST /api/v1/plugin` (no user signature) exists only in dev builds (section 3.5) and answers 403 there unless `HEIMDALL_ENABLE_DEV=true` or Development.
* **Distribution** (section 9): agents do not fetch the bundle themselves. It reaches them as a signed configuration
  change that sets only `TrustedCaCertificatesPem` (`SET_MASTER_POLICY`; the agent merges named properties onto its
  config):
  * automatically after every trust-store change (CA import, a new self-signed or completed subordinate Heimdall CA,
    disable, enable, delete), for every organisation's agents (`TrustBundleDistributor`; nothing is queued without
    `HEIMDALL_MASTER_PRIVATE_KEY`, only logged);
  * on demand from Certificates & Trust → *Push trust bundle* (`POST /api/v1/certificatemanagement/trust-bundle/push`,
    called by the browser directly, `ItAdministration`): tenant IT administrators push to their
    own organisation's agents, platform administrators to a chosen organisation or all;
  * per agent from the Clients page command dialog (`UPDATE_CONFIG`; *Load Heimdall bundle* fills the editor from
    `GET /api/v1/certificatemanagement/trust-bundle`): endpoint managers may send exactly the backend's current bundle (the same
    certificates with the same `Heimdall-Trust-Source` marks), any other value of `TrustedCaCertificatesPem` needs
    `SystemAdministration`: a bundle that passes another CA off as Heimdall's, or drops the marks, changes what the
    agent accepts as its plugin countersigner and its broker.

### 11.1 Lua plugins: what the sandbox has to hold

A signed Lua plugin runs **inside the agent process** (root on Linux, SYSTEM or the service account on Windows) with no
OS confinement, so the agent's checks are the only boundary. After the security review r8 (2026-11-26) they are:

* **Files** (F1): a Lua plugin's `fs.read:<dir>` / `fs.write:<dir>` needs a scoped entry in the agent's
  `AllowedPluginCapabilities` (neither `*` nor the default unscoped `fs.read` / `fs.write` covers it); the operating
  system's directories stay closed even inside a granted scope unless the policy names a directory inside them; the
  agent's own directories stay closed always; no link is followed from the volume root on. The plugin status says
  `applied: false` for its confinement. Rules: `docs/api/LUA_AGENT_API.md` 4.10.
* **Secrets** (F7): `agent.secret(name)` reads `HEIMDALL_PLUGIN_SECRET_<NAME>`, a namespace of its own; the agent's
  keys and the kiosk terminal token (`HEIMDALL_TERMINAL_TOKEN`, granted by the default policy entry
  `secret:terminal-token` for the built-in kiosk plugin) are never returned to a Lua plugin. A process plugin's
  environment carries no plugin secret except those its granted `secret:<name>` capabilities name (r9 N2).
* **PLC commands** (F4): only `plc.command` writes the command hand-over (`fParam[0..3]`, `nCommand`, `nRequestId`, in
  one call under the driver's lock); `plc.write` refuses those members, so no writer can combine its command with
  another's parameters or replay the previous command.
* **Allocation and CPU inside one built-in** (F2, F3; shared with the backend's server scripts): `table.concat`,
  `string.rep` and the growth of `string.gsub` are capped at 1,000,000 characters, `unpack` and `string.byte` at
  100,000 values, before they allocate; pattern matching is the sandbox's own Lua 5.2 matcher, which checks the time
  budget, cancellation and an abandon every 1,024 steps, so a backtracking pattern ends at the budget and an
  abandoned call does not keep a thread spinning.
* **Refused-capability log lines** (F5): logged once per function and capability name (never the script's path or
  secret name, so no control characters reach the log), at most 64 per instance, through the plugin's log rate limit.
* **Special files** (F6): `fs.read` reads at most 1 MiB + 1 byte whatever the file reports (`/dev/zero` and `/proc`
  files report 0) and refuses a file that cannot seek (FIFO, socket, terminal); on Linux it opens non-blocking.
* **Windows path forms** (F8): alternate data streams (`::$INDEX_ALLOCATION`), 8.3 short names, device and
  extended-length paths, reserved device names and segments with a trailing dot or space are refused before the
  prefix checks, so a protected directory cannot be reached under another name. Unit-tested on the path forms; not run
  on a Windows host.
* **PLC write audit** (F9): a write is refused, before anything is sent, when the durable audit outbox has less than
  16 KiB left; a full outbox refuses a new record instead of dropping a queued one.
* **`telemetry.latest`** (F10): per-plugin quota (1,000 keys) and eviction by arrival order, not by the
  plugin-chosen timestamp.
* **Values leaving Lua and print** (r9 N1): `json.encode`, `kv.set`, `events.emit`, a command's return value and an
  action's result count a value's characters while converting it, before any JSON text is built (5,000 references to
  one 1 MB string were 5,000 nodes but 5 GB of text); `print` cuts its line at 1,000,000 characters before building
  it, `string.format` refuses a result that could exceed it.
* **Retained bytes of `telemetry.latest`** (r9 N3): the unit is cut to 32 characters before the hub keeps it.
* **Check, then open** (r9 N5): on Linux the file functions open every path component with `O_NOFOLLOW` relative to
  the directory above it (`openat`), so a link swapped in after the check is refused, not followed; a FIFO or other
  non-regular file and an executable file are not written. On Windows (r10 A1) each directory is opened as itself
  (`FILE_FLAG_OPEN_REPARSE_POINT`) and held open, and the file's handle must have the checked final path
  (`GetFinalPathNameByHandle`) before anything is written; programs, libraries and scripts (`.exe`, `.dll`, `.ps1`,
  ...) are not written. That Windows code has not been run on Windows yet. On macOS and FreeBSD the path is still
  opened as checked (the race remains there; `docs/api/LUA_AGENT_API.md` 4.10).
* **More closed directories** (r9 N6-N8): `/var/lib`, `/var/spool`, `/var/log`, `/opt`, `/srv` and
  `C:\ProgramData\Beckhoff` joined the system directories; a policy entry naming a system directory itself no longer
  opens it (only a directory strictly inside it does); UNC paths to the machine itself are refused on Windows.
* **System directories of every supported host** (r10 A2): every Unix-like host closes the union of the Linux,
  FreeBSD / TwinCAT/BSD and macOS directories (`/var/cron`, `/var/at`, `/var/db`, `/var/www`, `/var/cache`,
  `/private`, `/Library`, ...; case-insensitive on macOS); Windows closes all of `ProgramData` and the directories on
  the agent's `PATH`. Rule and list: `docs/api/LUA_AGENT_API.md` 4.10.
* **Lua error text** (r9 N4): the text of a Lua error (`error("...")`, chosen by the script) is cut to 4,000
  characters and its control characters replaced before it reaches the log, the plugin status or a command's output;
  the warnings of failing `on_tick` / `on_telemetry` / `on_stop` calls and of refused PLC writes go through the
  plugin's log rate limit.

## 12. Direct Browser Access to the Backend: Module Gating and Cross-Site Requests

The web app calls the backend's `/api/v1/*` and `/hubs/*` directly on its own origin for everything the BFF does not
own (`FRONTEND_AND_PWA.md` 1.1 and 1.2): the reverse proxy routes them straight to the backend, or, when only the
frontend container is published, Nitro passes them through unchanged (`server/utils/backendPassThrough.ts`: the
browser's cookie and headers, no credential of the BFF's, `X-Forwarded-*` set from what it received first-hand; the
scheme and host from a proxy in `HEIMDALL_TRUSTED_PROXIES` when the request came through one, so behind a TLS proxy
the backend's own origin is `https://...`, security review r9 P2). The
backend authenticates the Better-Auth session cookie itself (`BetterAuthHandler`), so every check a browser call
depends on must be in the backend:

* **Module gating** (`Security/ModuleGate.cs`, `docs/MODULE_ARCHITECTURE.md` 4D). Every controller and hub names its
  module; an endpoint of a disabled module answers every caller 503 `ModuleDisabled` before authentication. Before
  this, only the BFF refused them, and a disabled module's `/api/v1` endpoints were reachable through the documented
  proxy route and the published backend port.
* **Cross-site requests** (`Security/CrossSiteRequestGuard.cs`, API reference 1.1). SameSite=Lax (Better-Auth's
  default) does not stop a page on another host of the same site (a sibling subdomain) and does not apply to WebSocket
  handshakes of the same site; CORS stops reading responses, not sending simple POSTs. The guard accepts an unsafe
  request, or any `/hubs/*` request, that carries the session cookie only with `Sec-Fetch-Site: same-origin` or an
  `Origin` (else `Referer`) equal to the backend's own origin (scheme and host, from `X-Forwarded-Proto` /
  `X-Forwarded-Host` only when the peer is in `RateLimiting:TrustedProxies`) or listed in `ALLOWED_ORIGINS` (the CORS
  list). Otherwise 403 `CrossSiteRequestRejected`, including when none of these headers is present (fail closed).
  `Sec-Fetch-Site: none` is not enough on its own: no legitimate unsafe API call is made outside a page.
  * Exempt, because they are not ambient: `Authorization` (the BFF's bearer token), `X-Api-Key` (automation keys) and
    `X-Extension-Key`; a page cannot add them to a cross-origin request without a CORS preflight that only allowed
    origins pass. Requests without the cookie (agent key, BFF service key, webhook signatures) are not guarded. The
    guard runs after authentication and judges by the credential that authenticated the request: a request the
    session cookie authenticated stays a cookie request when it also carries one of those headers (the handler reads
    the cookie first), and a request that runs as the dev administrator gets the dev-administrator rule below.
  * The SignalR WebSocket upgrade is checked the same way (cross-site WebSocket hijacking); negotiate is a POST and
    passes from the web app's origin (dev: `http://localhost:3000` → `:5099`, an allowed dev origin; production: same
    origin). A hub GET without any browser header (the .NET SignalR client) passes.
  * Development: cookie requests get the same rule. An unauthenticated request runs as the dev administrator (dev
    builds), which a page of any site could otherwise use. Such a request with any browser header (`Sec-Fetch-Site`,
    `Origin`, `Referer`) is accepted only from an origin on the allowed list (the dev servers, Swagger UI on the
    backend); `same-origin` and the own origin do not count there, because DNS rebinding makes a hostile page "same
    origin" with a backend that needs no credential (a cookie is bound to its host name, so cookie requests are not
    affected). The rule follows the principal, not the headers: a presented credential that does not resolve (any
    `Authorization` that is not a known bearer token, a forged session cookie, a non-`hmd_` `X-Api-Key`) also runs
    as the dev administrator, so such a request is judged by this rule too (review r8 C1: those headers used to
    exempt it or turn it into a "cookie request" accepted as same-origin). Without browser headers (curl, tests,
    scripts) it passes.
* **Session cache** (`BetterAuthHandler`, security review r9 S2 / P1). The backend caches a session it resolved from
  `auth.session` (role, permissions, active organisation) in memory and in Redis, so a request costs no database
  query. A cache entry is only trusted when the backend itself signed it: HMAC-SHA256 over the session token, every
  field and an expiry, with a key derived from `HEIMDALL_ENCRYPTION_KEY`; the Redis key is a SHA-256 of the token
  (`backend:auth-session:v2:<hash>`), so Redis holds no usable token. Before, a `better-auth:session:<any string>`
  entry written into Redis made `Authorization: Bearer <that string>` whatever role the entry named (system
  administrator included); now an unsigned, changed, copied or expired entry is ignored and the database decides. An
  entry is used for at most **30 seconds** after the backend read the row (was 5 minutes). The BFF evicts the entry
  right after a sign-out, ban, role, organisation or membership change (`POST /api/v1/auth/session/evict`, best
  effort, 1.5 s timeout), which removes it from Redis and from the memory of the instance that receives the call.
  **Worst case:** a signed-out, banned or demoted session keeps its former rights on `/api/v1` and `/hubs` for up to
  30 seconds on another backend instance (its memory copy), or on any instance when the eviction call failed. A
  SignalR connection keeps the groups it was opened with, so it is closed when its session changes (security review
  r10 C-4, r9 D-7): the eviction call closes the session's hub connections on the instance that receives it, and every
  instance re-reads the sessions of its hub connections every 30 seconds (`HubSessionRegistry`) and closes those whose
  session is gone, expired, or resolves to another user, role, active organisation or permission set than at connect
  time (WebSockets and Server-Sent Events alike). The client reconnects and joins the groups of the session as it is
  now: a demoted platform administrator leaves `platform-admins` within 30 seconds. The handler does not check
  `auth.user.banned` itself: Better-Auth deletes a banned user's sessions.
* **Tenant from the session only.** No endpoint reads a client `X-Organization-Id`; a platform administrator's task
  board task or task tracker connection belongs to the session's active organisation (or the one named in the body).
  The BFF sends none either (its calls carry the session bearer only).
* **Checks that existed only in the BFF were moved into the backend** before the routes were deleted (they were
  already bypassable through the reverse proxy's `/api/v1/` route and the published backend port):
  * `POST /api/v1/inventory` binds an intake DTO (the fields the web app sends), not the entity graph: nested
    `children` (with their own organisation), cross-tenant `machineId` / `parentId` / `clientPcId`, nested
    manufacturer / supplier / team objects, metadata and stock without a ledger entry are no longer taken from the body.
  * `POST` / `PUT` / `DELETE /api/v1/technician/rules`: the dedication governance (who may dedicate whom, technology
    scopes not for shift leaders) is enforced from the caller's claims (`Security/DedicationGovernance.cs`); the body is
    a write DTO without id, organisation or `AssignedByRole`.
  * `POST` / `PUT /api/v1/SecurityGroupMapping` (session): requester and approver are the caller, not body values.
  * `POST /api/v1/Delegation/groups`: a name is required and initial members must be users of the group's
    organisation; `PUT /api/v1/machine/{id}/status` and `POST .../decommission` refuse a blank status or reason.
  * Task tracker connections call only public addresses (review r9 A-3, `Security/OutboundAddressGuard.cs`): loopback,
    link-local (cloud metadata), private, shared, unique-local, multicast and reserved addresses are refused when a
    connection is saved and again in the HTTP handler's connect callback, on the address actually connected to (DNS
    rebinding), with no redirects followed; private networks only where `TaskTrackers:AllowedPrivateNetworks` lists
    them. The connection test returns a bounded, sanitised status, not the tracker's data.
  * Outbound guard hardening (review r10 B-5 / B-6): a name the backend cannot resolve is refused before sending
    (behind a proxy the connect check sees only the proxy, whose resolver may know internal names); tracker calls
    ignore the environment's `HTTP(S)_PROXY` and use only an explicit `TaskTrackers:Proxy`, which must enforce its own
    egress rules. IPv6 forms that carry an IPv4 address (IPv4-mapped, IPv4-compatible `::/96`, NAT64 `64:ff9b::/96`
    and `64:ff9b:1::/48`, 6to4 `2002::/16`) are judged by that address too. Never allowed in addition: `192.0.0.0/24`,
    `192.88.99.0/24`, `192.0.2.0/24`, `198.51.100.0/24`, `203.0.113.0/24`, `2001:db8::/32`, `100::/64`, Teredo
    `2001::/32`, ORCHID `2001:10::/28` and `2001:20::/28`; opt-in like private ranges: `198.18.0.0/15`,
    `2001:2::/48`, `fec0::/10`, `64:ff9b:1::/48`. Opening `172.16.0.0/12` also opens the compose network
    (`172.30.241.0/24`: PostgreSQL, Redis, the backend): list the Jira host's own network instead.
  * `POST` / `PUT /api/v1/tickets` bind write DTOs, not the entity (review r9 A-2): the change history, timing and
    KPI fields (`startedAt`, `qrScannedAt`, `reactionTimeMinutes`, `resolvedAt`), `reservedBy` and the status are the
    server's; a new ticket is `Open` or `InProgress`, `PUT` changes no status, and `PATCH .../status` takes the
    canonical statuses only and records the change with the caller.
  Checks that still live only in the BFF are why their routes remain (`FRONTEND_AND_PWA.md` 1.2): the 3D model link
  rule, the PKI input checks, plugin-control field narrowing, ticket template state, inventory business rules.

### 12.1 The BFF's own routes

The Nitro routes that remain (`FRONTEND_AND_PWA.md` 1.2) call the backend with the session's bearer token or the
BFF's service key, which the backend's cross-site guard exempts, so the checks a browser request depends on there
have to be in Nitro (security review r8 C2, L1, L2, I1):

* **Backend paths built from ids** (`server/utils/backendProxy.ts` `sanitizeProxyPath`, used by `backendFetch`,
  `backendRequest`, the proxies and the pass-through). The path is split into segments as received and each segment
  is decoded on its own, so decoding never moves a segment boundary; an encoded `/` or `\` (`%2F`, `%5C`) is refused
  with 400 (an id `a/b` in `AgentCommand/${encodeURIComponent(id)}/update-config` used to become two segments), as
  are `.`, `..`, double encoding and anything outside `[A-Za-z0-9._~@:+-]` after decoding.
* **One path for the router and the guards** (`server/middleware/01.requestPath.ts`, `server/utils/requestPath.ts`).
  The session guard (`03.apiAuth`) and the module gate (`02.moduleGating`) decided on `getRequestURL().pathname`,
  which `new URL()` normalises (`..`, `%2e%2e`, `\`), while the router matches h3's `event.path`, where those stay
  literal: `GET /api/organizations/%2e%2e/invitations` reached `organizations/[id]/invitations` while the guard saw
  the public `/api/invitations` (the handlers' own `requireUser` still refused it). Now every `/api` and `/hubs`
  request with a `.` or `..` segment (encoded or not), a backslash, an encoded `/` or `\` (except the OCSP GET path,
  whose base64 needs `%2F`) or broken percent-encoding is answered 400 before routing, and both middlewares decide on
  `event.path`. A path with such a segment is never public in `isPublicApiPath`.
* **No backtracking regular expressions on request input** (security review r10 D-1). Nitro runs every request on one
  event loop, so one slow match stops sign-in, the pass-through and the kiosk relay for everyone. The machine
  document import found a ```` ```json ```` fence with `/```(?:json)?\s*([\s\S]*?)\s*```/`, which takes cubic time on an
  unclosed fence followed by whitespace (2,000 spaces: about 3 s; the route accepts 2,000,000 characters); it is now
  two `indexOf` scans. The session guard's `replace(/\/+$/, '')` was quadratic in a run of slashes before sign-in
  (16,000 slashes: about 1 s per request); it is now a loop (`withoutTrailingSlashes`). The other expressions in
  `server/` were checked: they are anchored at the start, single character classes, or run on values that are
  bounded, collapsed first or set by the operator.
* **The browser keeps no authenticated answer** (security review r10 D-2; `FRONTEND_AND_PWA.md` 4.3, 4.4). The service
  worker leaves `/api/`, `/admin/` and `/hubs/`, other origins and URLs with a query string to the network and stores
  only static files and the app shell; its cache version was raised so the old cache (with `get-session`, `/api/v1`
  data and Identity Studio's session list) is deleted. Sign-out deletes every cache, the offline tickets and queue and
  the ticket draft.
* **Request bodies are limited on the stream on every route** (security review r10 D-3;
  `server/middleware/05.requestBodyLimit.ts`). The r9 limit covered only the proxies; the other routes read bodies
  with h3's `readBody` / `readMultipartFormData` without a limit, and a chunked body (no `Content-Length`) got past
  the routes' own length checks, also before sign-in (the OCSP POST, the automation key routes). Now every `/api`
  route and Identity Studio refuses a declared length over its limit at once (413) and collects a chunked body only
  up to it, when the route reads it: 1 MiB by default, 8 MiB for the machine document and ticket template imports,
  10 MiB + 64 kB for ticket attachments, 64 kB for OCSP. The `/api/v1` pass-through, `/hubs` and the task tracker
  webhook relay keep streaming with their own limits (30 MB, 1 MiB, 1 MiB). The automation routes refuse a request
  without an automation key (401) before they read its body. Better-Auth's routes get the 1 MiB limit too; an over-long
  body there fails as Better-Auth's own body error rather than 413.
* **Ticket comment decorations are the server's** (security review r10 D-4; `comments.post.ts`). A comment's
  `transition` and `attachments` were stored as sent and shown to everyone who opens the ticket (a status change that
  never happened, a "signed approval" tile linking anywhere). A `transition` is now kept only when it is the status
  change the same user made on that ticket through `PATCH /api/tickets/{id}` in the last ten minutes, once, with the
  user as actor and no reason; `attachments` only as ids the backend lists for the ticket, rebuilt from the backend's
  list. Comment text is at most 10,000 characters (the backend's limit, 400 before the backend).
* **Framing and other CSP directives** (security review r10 D-8; `nuxt.config.ts`): `frame-ancestors 'self'` (with
  `X-Frame-Options: SAMEORIGIN` for older browsers), `base-uri 'self'`, `object-src 'none'`, `form-action 'self'`.
  `script-src` still allows `'unsafe-inline'` and `'unsafe-eval'`; what removing them takes is in `docs/TODO/TODO.md`.
* **`/hubs` pass-through headers** (`server/utils/backendPassThrough.ts` `HUB_DROPPED_HEADERS`). The hub serves
  signed-in users by their session cookie only, so the pass-through also drops the agent key, machine identifier,
  `X-Api-Key`, `X-Extension-Key` and `X-Organization-Id` a client sent there (it already dropped the service key,
  the workstation certificate and the forwarding headers). `/api/v1` keeps them: agent-key endpoints and automation
  keys are legitimate callers there and reach the backend the same way through the reverse proxy.
* **Cross-site requests to the BFF's own routes** (`server/middleware/04.crossSiteRequestGuard.ts`,
  `server/utils/crossSiteRequest.ts`). The BFF calls the backend with the session's bearer token, which the
  backend's guard exempts, so its write routes were protected by SameSite=Lax alone, which a page on a sibling host
  of the same site passes. Nitro now applies the backend's rule to every unsafe request to `/api/**` and
  `/admin/studio/**` that carries the Better-Auth session cookie (either name) or Identity Studio's cookie: accepted
  with `Sec-Fetch-Site: same-origin`, or an `Origin` (else `Referer`) equal to the app's own origin or an allowed
  origin (`BETTER_AUTH_URL`, `ALLOWED_ORIGINS` when set on the frontend, the dev servers in dev builds). The own origin
  is the connection's scheme and `Host`; `X-Forwarded-Proto` / `X-Forwarded-Host` (right-most value) count only from
  a peer in `HEIMDALL_TRUSTED_PROXIES`. `Origin: null`, a non-http(s) `Referer` and a cookie request without any of
  these headers are refused: 403 with the backend's `CrossSiteRequestRejected` body, so the app shows the same message.
  * Not guarded, because they authenticate otherwise: requests without the cookie (kiosk tokens and certificates,
    automation keys, a bearer token). A kiosk request that does carry the session cookie is guarded.
  * Exempt routes, each with its own check: `/api/auth/**` (Better-Auth's `originCheckMiddleware` refuses a non-GET
    request with cookies from an origin outside `trustedOrigins`, which default to `BETTER_AUTH_URL`; Heimdall's own
    `/api/auth/sso/**` stays guarded), `/api/v1/**` (the backend guard sees the browser's own headers through the
    pass-through; the BFF routes there take no cookie) and the task tracker webhooks (relayed without credentials).
  * Dev builds with dev features on: a request on `/api` without a session that resolves runs as the BFF's synthetic
    dev administrator, so it gets the backend's dev-administrator rule: without any browser header (curl, tests, the
    e2e global setup) it passes; with one, only an `Origin` (else `Referer`) on the allowed list counts, not
    `same-origin` (DNS rebinding).

## 13. Sign-in and Identity Studio

### 13.1 Identity Studio (`/admin/studio`)

Identity Studio (better-auth-studio, mounted in Nitro by `server/utils/studioHandler.ts`) reads and writes the whole
`auth` schema of every organisation, so it is a platform tool (security review r10 E1):

* **Who:** platform administrators only (`system_admin`, `heimdall_admin`, `admin`), signed in to Heimdall itself.
  The caller is the user of the request's Heimdall session cookie, with role and suspension read from the database
  on every request, reads included (`studioWriteGuard.ts` `authorizeStudioRequest`). A tenant `it_admin`, everyone
  else and a suspended administrator get 403; a request without a Heimdall session 401 (a browser navigation is sent
  to `/auth/login`). A ban, a demotion, a revoked session or a sign-out therefore ends Studio access at once.
* **No Studio sign-in of its own:** Studio's password sign-in (`/api/auth/sign-in`) and OAuth start are closed with
  one answer for everybody (404, the same body for a right password, a wrong one and an unknown account). It checked
  no ban, no MFA and no rate limit, and its 403 / 401 told a right password from a wrong one. The BFF issues Studio's
  own cookie (1 hour) for the Heimdall caller instead; a Studio cookie without a Heimdall session, or of another
  user, is never accepted.
* **No secrets in answers:** every Studio JSON answer is scrubbed before it leaves (`scrubStudioSecrets`): session
  `token` (the backend takes a raw session token as a bearer, so a session listing was a way to act as any
  administrator), password hashes, OAuth access, refresh and ID tokens, client secrets, MFA secrets and backup codes,
  API keys and private keys become `[redacted]`, and a password inside a URL (the database URL in `/api/config`) is
  replaced. Answers are sent with `Cache-Control: no-store`.
* **Tools only in development builds:** Studio's tools and seeding (`/api/tools/*`, `/api/seed/*`, `seed-*`: `.env`
  writers, migrations, table exports, token minting, test data) answer 404 unless the build has dev features and
  `HEIMDALL_ENABLE_DEV=true`; there they are for `system_admin` only.
* **Writes** pass the admin-endpoint rules as before (rank rule, no own role change, organisations for platform
  administrators, unknown writes `system_admin` only).
* **`STUDIO_ALLOWED_IPS`** is matched on the client address the BFF determines (`forwardedFor.ts`
  `trustedClientAddress`: the socket peer, or the right-most address a proxy in `HEIMDALL_TRUSTED_PROXIES` forwarded);
  the client's own `X-Forwarded-For`, `X-Real-IP`, `Forwarded` and similar headers are removed before Studio sees them.

### 13.2 User administration stays within the organisation

Better-Auth's admin endpoints (`/api/auth/admin/*`) check the rank rule in `server/utils/adminGuard.ts`. Below the
platform administrators (that is, `engineering_admin` while *Engineering admins may manage accounts* is on), an
action on another user (role, password, suspension, sessions, update, removal) also needs the actor and the target
to be members of a common organisation, `create-user` needs the actor's active organisation (the new account joins
it, `adminCreatedUserMembership`), and `impersonate-user` is refused (security review r10 E2: the rank rule alone
let an organisation's engineering administrator take over lower-ranked accounts of every organisation). Platform
administrators act on every organisation.

### 13.3 Permission grants

`PUT /api/users/:id/permissions` (today only `organizations.manage`) is for holders of the OrganizationManagement
right by role. A caller changes only permissions their role holds, and below the organisation administrators
(platform administrators, plant director) only for users who share an organisation with them; otherwise 403
(security review r10 E4: a tenant's `group_leader` granted or revoked `organizations.manage` in every organisation).

### 13.4 A suspension ends the user's sessions

Better-Auth's own `ban-user` deletes the user's sessions; Identity Studio's ban only wrote the flag, and no layer
read `banned`, so a banned user kept the app and `/api/v1` (security review r10 B-2). Now:

* a ban in Identity Studio (`/api/admin/ban-user`, `/api/users/:id/ban`, an update with `banned: true`) deletes
  the user's session rows and evicts their tokens from the backend's session cache (`sessionSync.ts`
  `revokeAllSessionsOfUser`);
* the BFF reads a session of a suspended user (a ban without an expiry, or one still ahead) as no session
  (`requestSession.ts`, and `/api/auth/get-session` answers `null`, `banState.ts`);
* the backend's session query refuses a user with `banned = true` (`BetterAuthHandler.cs`); a cached entry written
  before the ban lives at most its 30 s. A timed ban that has expired is lifted by Better-Auth at the user's next
  sign-in, so until then the backend still refuses that user.

### 13.5 Password sign-in limits

* **Client address** (security review r10 B-1): Better-Auth's own limiter (production builds: 3 sign-in requests
  per 10 s per address and path) read the address from `X-Forwarded-For`, which a client sets freely (a new value
  per request lifted the limit), and without the header put every client into one bucket (one client could lock
  everybody out). `server/api/auth/[...all].ts` now replaces the header with the address the BFF determines
  (`forwardedFor.ts` `trustedClientAddress`: the socket peer, or the right-most entry a proxy in
  `HEIMDALL_TRUSTED_PROXIES` forwarded) before Better-Auth sees the request.
* **Failed attempts** (`server/utils/signInAttemptGuard.ts`, every build): 10 wrong passwords per account (e-mail or
  user name, from any address) and 30 per client address within 15 minutes; then `/sign-in/email` and
  `/sign-in/username` answer 429 with `Retry-After` and one message, whether or not the account exists, until the
  oldest failure leaves the window. A successful sign-in clears the account's count. In memory per BFF instance.
  Someone who knows an address can keep that account's password sign-in locked for 15 minutes at a time; single
  sign-on is not counted. The account is the field the route signs in with (`email` on `/sign-in/email`, `username`
  on `/sign-in/username`), never another field of the body. Better-Auth also accepts form bodies, which the BFF does
  not read the account from, so a password sign-in without a JSON `Content-Type` is answered 415 before Better-Auth
  sees it; the app only sends JSON. Each limiter tracks at most 10,000 keys and drops the least recently failing one
  beyond that, so a client that produces failures for 10,000 other keys within the window can clear one account's
  count; the address limit makes that cost about 330 addresses per round.

### 13.6 No account enumeration before sign-in

What the public `/api/auth` and `/api/invitations` routes answer does not depend on whether an account exists
(security review r10 B-4):

* **Sign-up** (`/sign-up/email`): the invitation check runs in `hooks.before`, before Better-Auth looks the address
  up (`invitationStore.ts` `checkSignUpInvitation`), so an existing and an unknown address without a valid invitation
  for that address get the same 403 `INVITATION_REQUIRED`. Before, Better-Auth answered 422 "user already exists" for
  an existing one.
* **User names:** `/is-username-available` is disabled (404); the app never used it.
* **Sign-in** answers 401 alike for an unknown account and a wrong password, and Better-Auth hashes a dummy password
  for unknown accounts, so the timing matches; the per-account limit (13.5) counts unknown accounts the same way.
* **Password reset** is not configured: the endpoint refuses every address alike.
* **Invitation lookup** needs the 256-bit token; **SSO status** names no account.
