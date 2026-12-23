## ADDED Requirements

### Requirement: Diagnose original post research
The built-in worker SHALL distinguish failed post lookups from failed media reads and report model source URL candidate counts when requested. Diagnostics MUST NOT include raw responses, credentials, paths or tag values.

#### Scenario: Research returns an invalid result
- **WHEN** a model response fails JSON extraction, deserialization or strict validation
- **THEN** the failed run SHALL include a bounded diagnostic identifying the failing step and any prior local post check statuses without applying partial tags.
