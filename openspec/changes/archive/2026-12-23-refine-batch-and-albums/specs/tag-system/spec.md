## ADDED Requirements

### Requirement: Game captures and official CG release evidence
The built-in library SHALL distinguish gameplay screenshots from game CG and provide a research-only open URL for a verified official release grouping the specific CG. Existing assignments in pristine v5 MUST survive upgrade and custom libraries MUST remain unchanged.

#### Scenario: No release found
- **WHEN** research finds only a repost or game homepage
- **THEN** it MUST return none for the official CG set URL
