# Storage & Recovery Delta

## ADDED Requirements

### Requirement: Portable AI profiles and local credentials
The app MUST keep connection IDs, names, adapter, endpoint, model, mode and non-secret options in ConfigRoot settings. It MUST keep saved API keys in current-user, machine-local Windows generic credentials bound to profile ID, adapter and normalized HTTPS API root. Keys MUST NOT be emitted into portable settings, StoreRoot, job documents, logs, diagnostics or exports. The app MUST reject URL credentials, queries and fragments and MUST NOT follow redirects on authenticated API requests. Only the default official DeepSeek endpoint MAY use the fixed DEEPSEEK_API_KEY fallback when no local key exists.

#### Scenario: Independent setup
- **WHEN** a user starts a fresh installation without DSH or any data from another installation
- **THEN** a preset is available immediately and the user can configure a local key
- **AND** distinct settings roots upgrading identical legacy model options MUST have independent credential targets

#### Scenario: Failed settings edit
- **WHEN** saving or deleting a connection fails
- **THEN** the app MUST preserve the prior settings and restore any changed credential or report an explicit rollback failure

#### Scenario: Keep a key across application changes
- **WHEN** the same user on A changes drives, switches StoreRoot, renames a connection or changes its model while retaining the connection ID, adapter and endpoint
- **THEN** the connection still resolves the stored key without another sign-in

#### Scenario: Change destination
- **WHEN** the API root changes to a new host or path prefix
- **THEN** no previously saved credential for the old destination is used at the new one
- **AND** a custom endpoint cannot select arbitrary environment variables

### Requirement: Safe migration of previous AI configurations
The app MUST migrate old direct API configuration before normal settings saves and worker startup. It MUST verify local credential storage before removing a legacy plaintext key by atomic settings replacement. Migration MUST be resumable and MUST NOT overwrite a conflicting local credential without user action. Custom endpoints require destination confirmation. The app MUST warn about existing app-private DSH credential copies and MUST NOT delete user DSH files.

#### Scenario: Credential storage is unavailable
- **WHEN** a legacy plaintext key exists and writing or reading back the local credential fails
- **THEN** the old settings remain intact, migration is reported as incomplete and no API job starts
- **AND** normal settings saves cannot silently discard the original key

#### Scenario: Upgrade completed
- **WHEN** the credential is verified and settings replacement succeeds
- **THEN** settings retain the old model, endpoint, timeout and reasoning options without the plaintext key
- **AND** subsequent starts reuse the same profile ID and local credential
