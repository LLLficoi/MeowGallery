# Tag System Delta

## ADDED Requirements

### Requirement: Linked open tag context menu and inline open tag editing
For open tag values whose text is an absolute `http://` or `https://` URL, the right-side tag details and applied tag summary MUST expose a context menu with “复制标签路径” (copy the tag's link text to the clipboard) and “打开链接” (open the URL in the system browser only after an explicit menu selection); non-link tags MUST NOT show this menu. In the tag details editor, left-clicking an active positive open tag value MUST enter inline text editing for that value instead of toggling or clearing it; saving replaces that value with normalized text, preserves sibling values of the type, and marks the type as a manual Override, while cancelling leaves values unchanged. Selecting “无” MUST continue to clear positive values and store a manual none sentinel, `+ 添加` MUST continue to add a value, and edit mode MUST provide an explicit way to remove the edited value.

#### Scenario: Right-click a linked open tag
- **WHEN** the user right-clicks a link-valued open tag in the tag details or applied tag summary
- **THEN** a context menu displays “复制标签路径” and “打开链接”
- **AND** choosing “复制标签路径” copies the link text to the clipboard
- **AND** choosing “打开链接” opens the URL through the existing external-link action
- **WHEN** the user right-clicks a non-link tag
- **THEN** this menu is not displayed

#### Scenario: Left-click an active open tag value
- **WHEN** the user left-clicks an active positive value of an open tag in the tag details editor
- **THEN** the value enters inline text editing prefilled with its current text instead of being removed or cleared
- **WHEN** the user saves a changed text
- **THEN** the value is replaced with the normalized new text, sibling values are preserved, and the open type becomes a manual Override
- **WHEN** the user cancels editing
- **THEN** the original value and sibling values remain unchanged

#### Scenario: Clear or remove open values
- **WHEN** the user left-clicks the open type's “无” option
- **THEN** positive values are cleared and a manual none sentinel is stored
- **WHEN** the user chooses remove while editing an active value
- **THEN** only that value is removed and the remaining values stay active
