## MODIFIED Requirements

### Requirement: Open research prompt
For every image the built-in DSH worker MUST first read the exact image with `read_image`, then evaluate closed types from the existing library and open types from visual evidence plus, when necessary, read-only web search/fetch. Open-type prompt rules MUST cover: official IP names plus common abbreviations as separate values when known; visible characters and for cosplay the cosplayed character; a separate coser identity only when reliably attributable to the cosplayer; source platforms preferring canonical `Bilibili`, `小红书`, `微博`, `X`, `Pixiv`, with Bilibili and 小红书 searched first for provenance; and only directly locatable original-post URLs for `source_url`. If evidence is insufficient the model MUST return only the type's none value and MUST NOT invent identities or URLs. The worker MUST continue to use the existing private DSH_HOME credentials patch, timeout, read-only permission, queue, per-run 4-image chunks and sequential processing.

#### Scenario: Web search unavailable or inconclusive
- **WHEN** the model cannot verify an image's IP or original source from visual evidence or web results
- **THEN** it returns only the none value for that open type
- **AND** it still returns confident results for other types

#### Scenario: Prioritize Bilibili and Xiaohongshu for provenance
- **WHEN** the requested scope includes `source_platform` or `source_url`
- **THEN** the worker prompt instructs the model to search Bilibili and 小红书 before other platforms while still accepting other platforms with reliable evidence
- **AND** unverified links remain subject to the existing source verification rules

### Requirement: DeepSeek research prompt
The direct worker prompt MUST tell the model to actively use `deepseek_web_search` with image/deep search to identify IP/character/coser/source instead of stopping after one text query, use `deepseek_read_url` on promising candidate pages, emit official IP names and common abbreviations as separate values, identify cosplayed characters and only separately attributable cosers, prefer canonical `Bilibili`, `小红书`, `微博`, `X`, `Pixiv` for source_platform while prioritizing Bilibili and 小红书 searches for provenance, restrict source_url to verified directly-locatable original posts, return none when inconclusive without fabricating, and finish with only one raw JSON object in the existing result schema.

#### Scenario: Inconclusive identity
- **WHEN** deep image search and candidate pages do not confirm an IP or original URL
- **THEN** the model returns the open type's none key instead of guessing or fabricating a link

#### Scenario: Source search priority
- **WHEN** the requested scope includes source fields
- **THEN** the direct research prompt prioritizes searching Bilibili and 小红书 for the original post before 微博, X, Pixiv and other platforms
