## MODIFIED Requirements

### Requirement: Game captures and official CG release evidence
The built-in library SHALL classify gameplay screenshots, game menus, game CG and game wallpapers as game regardless of official status and retain an optional open URL for a verified official release grouping the specific CG. The link MUST NOT be required to assign the game label or group images. Existing assignments in pristine v5 MUST survive upgrade and custom libraries MUST remain unchanged.

#### Scenario: No release found
- **WHEN** research finds only a repost or game homepage
- **THEN** it MUST return none for the official CG set URL
