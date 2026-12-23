## ADDED Requirements

### Requirement: Pixiv downloads with titles
The shared filename parser SHALL recognize a Pixiv artwork ID and zero-based page followed by a hyphen and a nonempty title, including filenames with a duplicate number. The title MUST NOT become part of the post URL.

#### Scenario: No model link for a titled download
- **WHEN** research requests both source fields for `12345678_p0-Title(1).jpg` and the model returns no URL
- **THEN** local verification SHALL compare page zero of artwork `12345678` and supply the canonical artwork URL and Pixiv platform on a match
- **AND** the filename alone MUST NOT establish a match.
