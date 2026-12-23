# AI Tagging Delta

## ADDED Requirements

### Requirement: Built-in OpenCode connection preset
The model connection editor SHALL provide an OpenCode preset alongside the DeepSeek research preset. Applying it MUST prefill the generic vision adapter (`chat-vision`), visual mode, the OpenCode Go OpenAI-compatible Chat Completions root `https://opencode.ai/inference/go/openai/v1`, and model ID `deepseek-v4.1-flash` (DeepSeek V4.1 Flash 1214), without saving the connection, writing credentials, or overwriting a user-customized connection name. The preset MUST pass profile validation and MUST NOT receive the official DeepSeek `DEEPSEEK_API_KEY` environment fallback.

#### Scenario: Fill the OpenCode preset
- **WHEN** the user clicks the OpenCode preset button in the model connection editor
- **THEN** the adapter becomes `chat-vision`, mode becomes visual, and the base URL and model fields contain `https://opencode.ai/inference/go/openai/v1` and `deepseek-v4.1-flash`
- **AND** the connection name is only replaced when it is empty or a built-in preset default name

#### Scenario: OpenCode preset request path
- **WHEN** a queued job runs with the saved OpenCode preset and a locally stored key
- **THEN** the request is sent to `https://opencode.ai/inference/go/openai/v1/chat/completions` with the derived JPEG data URL and no server-side research tools
- **AND** credentials must be saved locally for this endpoint rather than resolved from `DEEPSEEK_API_KEY`
