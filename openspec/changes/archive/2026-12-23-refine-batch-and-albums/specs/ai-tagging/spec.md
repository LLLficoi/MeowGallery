## ADDED Requirements

### Requirement: Research batch capacity
When no eligible visual work remains, research SHALL use the configured API capacity (1–8) subject to connection backoff. With visual work pending, research SHALL use at most two slots subject to the same ceilings. The app MUST keep the chosen strategy and per-image scope.

#### Scenario: Mixed queue drains
- **WHEN** four slots are available and both stages have work
- **THEN** at most two research calls start while visual work is pending
- **AND** four research calls may run once visual work finishes

#### Scenario: Filling an upgraded gallery
- **WHEN** an older image already has an active non-CG content value
- **THEN** the new CG release field MUST NOT trigger a fill-missing upload
