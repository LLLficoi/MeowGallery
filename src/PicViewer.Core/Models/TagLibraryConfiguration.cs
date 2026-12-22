using System.Text.Json;
using System.Text.RegularExpressions;
using System.Security.Cryptography;
using System.Text;

namespace PicViewer.Core.Models;

public sealed record TagLibraryChangeSummary(
    int AddedTypes,
    int RemovedTypes,
    int AddedValues,
    int RemovedValues,
    int RemovedAssignments,
    int RemovedManualAssignments,
    int ExpiredAssignments = 0,
    int ExpiredManualAssignments = 0,
    int RemovedOpenAssignments = 0,
    int RemovedManualOpenAssignments = 0,
    int ExpiredOpenAssignments = 0,
    int ExpiredManualOpenAssignments = 0)
{
    public bool HasChanges => AddedTypes + RemovedTypes + AddedValues + RemovedValues > 0;

    public bool HasDestructiveChanges => RemovedTypes > 0 || RemovedValues > 0 || RemovedAssignments > 0 ||
                                         RemovedManualAssignments > 0 || ExpiredAssignments > 0 ||
                                         ExpiredManualAssignments > 0 || RemovedOpenAssignments > 0 ||
                                         RemovedManualOpenAssignments > 0 || ExpiredOpenAssignments > 0 ||
                                         ExpiredManualOpenAssignments > 0;
}

public sealed record TagLibraryUpdateResult(bool Changed, TagLibrary Library, TagLibraryChangeSummary Change);

public sealed class TagLibraryConfigDocument
{
    public string? Version { get; set; }
    public List<TagLibraryConfigType> Types { get; set; } = new();
}

public sealed class TagLibraryConfigType
{
    public string Key { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string NameEn { get; set; } = string.Empty;
    public bool MultiSelect { get; set; }
    public bool IsOpen { get; set; }
    public string Description { get; set; } = string.Empty;
    public List<TagLibraryConfigValue> Values { get; set; } = new();
}

public sealed class TagLibraryConfigValue
{
    public string Key { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string NameEn { get; set; } = string.Empty;
    public bool IsNone { get; set; }
}

public static partial class TagLibraryRules
{
    private const int MaxTypes = 50;
    private const int MaxValuesPerType = 60;
    private const int MaxDescriptionChars = 4000;

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9_-]{0,63}$")]
    private static partial Regex KeyPattern();

    public static List<string> Validate(IReadOnlyList<TagTypeDefinition> types)
    {
        var errors = new List<string>();
        if (types.Count == 0)
        {
            errors.Add("标签库至少需要包含一个类型。");
            return errors;
        }

        if (types.Count > MaxTypes)
        {
            errors.Add($"标签类型数量不能超过 {MaxTypes} 个。");
        }

        var typeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < types.Count; i++)
        {
            var type = types[i];
            var typeLabel = string.IsNullOrWhiteSpace(type.Name) && string.IsNullOrWhiteSpace(type.Key)
                ? $"第 {i + 1} 个类型"
                : $"类型“{type.Name}”（{type.Key}）";
            if (string.IsNullOrWhiteSpace(type.Key) || !KeyPattern().IsMatch(type.Key.Trim()))
            {
                errors.Add($"第 {i + 1} 个类型 key 无效：key 必须以英文字母开头，只能包含字母、数字、下划线和连字符，最长 64 个字符。");
            }
            else if (!typeKeys.Add(type.Key.Trim()))
            {
                errors.Add($"标签类型 key 重复：{type.Key}（不区分大小写）。");
            }

            if (string.IsNullOrWhiteSpace(type.Name))
            {
                errors.Add($"{typeLabel} 的名称不能为空。");
            }
            else if (type.Name.Length > 80)
            {
                errors.Add($"{typeLabel} 的名称不能超过 80 个字符。");
            }

            if ((type.Description ?? string.Empty).Length > MaxDescriptionChars)
            {
                errors.Add($"{typeLabel} 的 AI 判断说明不能超过 {MaxDescriptionChars} 个字符。");
            }

            if ((type.NameEn ?? string.Empty).Length > 80)
            {
                errors.Add($"{typeLabel} 的英文显示名称不能超过 80 个字符（可留空，界面切换英文时回退显示英文 key）。");
            }

            if (type.IsOpen)
            {
                if (type.Values.Count != 1 || type.Values.Any(v => !v.IsNone))
                {
                    errors.Add($"{typeLabel} 是开放式类型，必须且只能保留一个“无”（isNone=true）值，不能预定义固定值。");
                }
            }
            else if (type.Values.Count < 2)
            {
                errors.Add($"{typeLabel} 至少需要 2 个值（包含一个“无”属性）。");
            }
            else if (type.Values.Count > MaxValuesPerType)
            {
                errors.Add($"{typeLabel} 的值数量不能超过 {MaxValuesPerType} 个。");
            }

            var valueKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var valueNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var valueNamesEn = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var noneCount = 0;
            for (var j = 0; j < type.Values.Count; j++)
            {
                var value = type.Values[j];
                var valueLabel = $"{typeLabel} 的第 {j + 1} 个值";
                if (string.IsNullOrWhiteSpace(value.Key) || !KeyPattern().IsMatch(value.Key.Trim()))
                {
                    errors.Add($"{valueLabel} key 无效：必须以英文字母开头，只能包含字母、数字、下划线和连字符，最长 64 个字符。");
                }
                else if (!valueKeys.Add(value.Key.Trim()))
                {
                    errors.Add($"{typeLabel} 的 value key 重复：{value.Key}（不区分大小写）。");
                }

                if (string.IsNullOrWhiteSpace(value.Name))
                {
                    errors.Add($"{valueLabel} 的名称不能为空。");
                }
                else if (value.Name.Length > 80)
                {
                    errors.Add($"{valueLabel} 的名称不能超过 80 个字符。");
                }
                else if (!valueNames.Add(value.Name.Trim()))
                {
                    errors.Add($"{typeLabel} 的值名称重复：{value.Name}（不区分大小写）。");
                }

                var nameEn = (value.NameEn ?? string.Empty).Trim();
                if (nameEn.Length > 80)
                {
                    errors.Add($"{valueLabel} 的英文显示名称不能超过 80 个字符（可留空，界面切换英文时回退显示英文 key）。");
                }
                else if (nameEn.Length > 0 && !valueNamesEn.Add(nameEn))
                {
                    errors.Add($"{typeLabel} 的英文显示名称重复：{nameEn}（不区分大小写）。");
                }

                if (value.IsNone)
                {
                    noneCount++;
                }
            }

            if (noneCount != 1)
            {
                errors.Add($"{typeLabel} 必须且只能有一个 isNone=true 的“无”属性（当前 {noneCount} 个）。");
            }
        }

        return errors;
    }

    public static bool DefinitionsEqual(TagLibrary current, IReadOnlyList<TagTypeDefinition> proposed)
    {
        if (current.Types.Count != proposed.Count)
        {
            return false;
        }

        for (var i = 0; i < proposed.Count; i++)
        {
            var oldType = current.Types.FirstOrDefault(t =>
                string.Equals(t.Key, proposed[i].Key, StringComparison.OrdinalIgnoreCase));
            var newType = proposed[i];
            if (oldType is null ||
                !string.Equals(oldType.Key, newType.Key, StringComparison.Ordinal) ||
                !string.Equals(oldType.Name, newType.Name, StringComparison.Ordinal) ||
                !string.Equals(oldType.NameEn ?? string.Empty, newType.NameEn ?? string.Empty, StringComparison.Ordinal) ||
                oldType.MultiSelect != newType.MultiSelect ||
                oldType.IsOpen != newType.IsOpen ||
                !string.Equals(oldType.Description ?? string.Empty, newType.Description ?? string.Empty, StringComparison.Ordinal) ||
                oldType.Values.Count != newType.Values.Count)
            {
                return false;
            }

            for (var j = 0; j < newType.Values.Count; j++)
            {
                var oldValue = oldType.Values[j];
                var newValue = newType.Values[j];
                if (!string.Equals(oldValue.Key, newValue.Key, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(oldValue.Key, newValue.Key, StringComparison.Ordinal) ||
                    !string.Equals(oldValue.Name, newValue.Name, StringComparison.Ordinal) ||
                    !string.Equals(oldValue.NameEn ?? string.Empty, newValue.NameEn ?? string.Empty, StringComparison.Ordinal) ||
                    oldValue.IsNone != newValue.IsNone)
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Content identity of one assignable value. Display order and sibling values are deliberately
    /// excluded: reordering or adding/removing other values does not expire this tag. Renaming the
    /// type/value or changing the type's AI description/isNone does, and the old assignment will be
    /// treated as deleted at that image's next AI update.
    /// </summary>
    public static string ComputeDefinitionDigest(TagLibrary library)
    {
        var builder = new StringBuilder();
        foreach (var type in library.Types.OrderBy(t => t.DisplayOrder).ThenBy(t => t.TypeId))
        {
            builder.Append(type.Key).Append('\n')
                .Append(type.Name).Append('\n')
                .Append(type.NameEn ?? string.Empty).Append('\n')
                .Append(type.Description ?? string.Empty).Append('\n')
                .Append(type.MultiSelect ? '1' : '0')
                .Append(type.IsOpen ? '1' : '0').Append('\n');
            foreach (var value in type.Values.OrderBy(v => v.DisplayOrder).ThenBy(v => v.ValueId))
            {
                builder.Append(value.Key).Append('\u001f')
                    .Append(value.Name).Append('\u001f')
                    .Append(value.NameEn ?? string.Empty).Append('\u001f')
                    .Append(value.IsNone ? '1' : '0').Append('\n');
            }
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant();
    }

    public static string ComputeDefinitionHash(TagTypeDefinition type, TagValueDefinition value)
    {
        var canonical = string.Join("\n",
            "meow-tag-v1",
            type.Key,
            type.Name,
            type.NameEn ?? string.Empty,
            type.Description ?? string.Empty,
            value.Key,
            value.Name,
            value.NameEn ?? string.Empty,
            value.IsNone ? "1" : "0");
        if (type.MultiSelect)
        {
            // Single-select hashes from schema v8 stay unchanged; toggling selection mode
            // changes the fingerprint and expires existing assignments for this type.
            canonical += "\nselection=multi";
        }

        if (type.IsOpen)
        {
            // Open types have no fixed positive values; the type-level definition itself is the
            // content identity. Toggling closed -> open expires old closed assignments.
            canonical += "\nopen=1";
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    public static bool IsAssignmentExpired(TagLibrary library, ImageTagAssignment assignment)
    {
        // Empty hashes are legacy/direct-store rows; schema v7 backfills persisted rows and all
        // service-created rows carry a hash. Such legacy rows are treated as unexpired.
        if (string.IsNullOrEmpty(assignment.DefinitionHash))
        {
            return false;
        }

        var type = library.FindType(assignment.TypeId);
        var value = type?.FindValue(assignment.ValueId);
        return type is null || value is null ||
               !string.Equals(assignment.DefinitionHash, ComputeDefinitionHash(type, value),
                   StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsOpenAssignmentExpired(TagLibrary library, ImageOpenTagAssignment assignment)
    {
        if (string.IsNullOrEmpty(assignment.DefinitionHash))
        {
            return false;
        }

        var type = library.FindType(assignment.TypeId);
        return type is null || !type.IsOpen ||
               !string.Equals(assignment.DefinitionHash, OpenTagRules.ComputeOpenTypeHash(type),
                   StringComparison.OrdinalIgnoreCase);
    }

    public static TagLibraryChangeSummary PreviewChange(
        TagLibrary current,
        IReadOnlyList<TagTypeDefinition> proposed,
        IReadOnlyList<ImageTagAssignment> currentAssignments,
        IReadOnlyList<ImageOpenTagAssignment>? currentOpenAssignments = null)
    {
        var oldTypes = current.Types.ToDictionary(t => t.Key, StringComparer.OrdinalIgnoreCase);
        var newTypes = proposed.ToDictionary(t => t.Key, StringComparer.OrdinalIgnoreCase);
        var addedTypes = newTypes.Keys.Count(k => !oldTypes.ContainsKey(k));
        var removedTypes = oldTypes.Keys.Count(k => !newTypes.ContainsKey(k));
        var addedValues = 0;
        var removedValues = 0;
        foreach (var pair in newTypes)
        {
            oldTypes.TryGetValue(pair.Key, out var oldType);
            var oldKeys = oldType?.Values.Select(v => v.Key).ToHashSet(StringComparer.OrdinalIgnoreCase) ??
                          new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var newKeys = pair.Value.Values.Select(v => v.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            addedValues += newKeys.Count(k => !oldKeys.Contains(k));
            removedValues += oldKeys.Count(k => !newKeys.Contains(k));
        }

        var removedAssignments = 0;
        var removedManual = 0;
        var expiredAssignments = 0;
        var expiredManual = 0;
        foreach (var assignment in currentAssignments)
        {
            var oldType = current.Types.FirstOrDefault(t => t.TypeId == assignment.TypeId);
            var oldValue = oldType?.FindValue(assignment.ValueId);
            if (oldType is null || oldValue is null)
            {
                continue;
            }

            if (!newTypes.TryGetValue(oldType.Key, out var newType) ||
                newType.FindValue(oldValue.Key) is not { } newValue)
            {
                removedAssignments++;
                if (assignment.IsManual)
                {
                    removedManual++;
                }

                continue;
            }

            var oldHash = string.IsNullOrEmpty(assignment.DefinitionHash)
                ? ComputeDefinitionHash(oldType, oldValue)
                : assignment.DefinitionHash;
            if (!string.Equals(oldHash, ComputeDefinitionHash(newType, newValue), StringComparison.OrdinalIgnoreCase))
            {
                expiredAssignments++;
                if (assignment.IsManual)
                {
                    expiredManual++;
                }
            }
        }

        var removedOpen = 0;
        var removedManualOpen = 0;
        var expiredOpen = 0;
        var expiredManualOpen = 0;
        foreach (var assignment in currentOpenAssignments ?? Array.Empty<ImageOpenTagAssignment>())
        {
            var oldType = current.Types.FirstOrDefault(t => t.TypeId == assignment.TypeId);
            if (oldType is null || !oldType.IsOpen)
            {
                continue;
            }

            if (!newTypes.TryGetValue(oldType.Key, out var newType) || !newType.IsOpen)
            {
                removedOpen++;
                if (assignment.IsManual)
                {
                    removedManualOpen++;
                }

                continue;
            }

            var oldHash = string.IsNullOrEmpty(assignment.DefinitionHash)
                ? OpenTagRules.ComputeOpenTypeHash(oldType)
                : assignment.DefinitionHash;
            if (!string.Equals(oldHash, OpenTagRules.ComputeOpenTypeHash(newType), StringComparison.OrdinalIgnoreCase))
            {
                expiredOpen++;
                if (assignment.IsManual)
                {
                    expiredManualOpen++;
                }
            }
        }

        return new TagLibraryChangeSummary(
            addedTypes, removedTypes, addedValues, removedValues, removedAssignments, removedManual,
            expiredAssignments, expiredManual, removedOpen, removedManualOpen, expiredOpen, expiredManualOpen);
    }
}

public static class TagLibraryCodec
{
    public static TagLibraryConfigDocument ToDocument(TagLibrary library)
    {
        return new TagLibraryConfigDocument
        {
            Version = library.Version,
            Types = library.Types.OrderBy(t => t.DisplayOrder).ThenBy(t => t.TypeId).Select(type => new TagLibraryConfigType
            {
                Key = type.Key,
                Name = type.Name,
                NameEn = type.NameEn ?? string.Empty,
                MultiSelect = type.MultiSelect,
                IsOpen = type.IsOpen,
                Description = type.Description ?? string.Empty,
                Values = type.Values.OrderBy(v => v.DisplayOrder).ThenBy(v => v.ValueId).Select(value => new TagLibraryConfigValue
                {
                    Key = value.Key,
                    Name = value.Name,
                    NameEn = value.NameEn ?? string.Empty,
                    IsNone = value.IsNone
                }).ToList()
            }).ToList()
        };
    }

    public static string Serialize(TagLibrary library)
        => JsonSerializer.Serialize(ToDocument(library), TaggingJobCodec.JsonOptions);

    public static bool TryDeserialize(string json, out TagLibrary? library, out List<string> errors)
    {
        errors = new List<string>();
        library = null;
        TagLibraryConfigDocument? document;
        try
        {
            document = JsonSerializer.Deserialize<TagLibraryConfigDocument>(json, TaggingJobCodec.JsonOptions);
        }
        catch (JsonException ex)
        {
            errors.Add("JSON 解析失败：" + ex.Message);
            return false;
        }

        if (document?.Types is null || document.Types.Count == 0)
        {
            errors.Add("标签库配置至少需要一个 type。");
            return false;
        }

        var types = new List<TagTypeDefinition>();
        var valueId = 1;
        for (var i = 0; i < document.Types.Count; i++)
        {
            var type = document.Types[i] ?? new TagLibraryConfigType();
            var values = new List<TagValueDefinition>();
            foreach (var value in type.Values ?? new List<TagLibraryConfigValue>())
            {
                if (value is null)
                {
                    errors.Add($"第 {i + 1} 个类型包含空 value。");
                    continue;
                }

                values.Add(new TagValueDefinition(valueId++, i + 1, (value.Key ?? string.Empty).Trim(),
                    (value.Name ?? string.Empty).Trim(), value.IsNone, values.Count, (value.NameEn ?? string.Empty).Trim()));
            }

            types.Add(new TagTypeDefinition(i + 1, (type.Key ?? string.Empty).Trim(), (type.Name ?? string.Empty).Trim(),
                i, values, (type.Description ?? string.Empty).Trim(), (type.NameEn ?? string.Empty).Trim(),
                type.MultiSelect, type.IsOpen));
        }

        var validation = TagLibraryRules.Validate(types);
        if (validation.Count > 0)
        {
            errors.AddRange(validation);
            return false;
        }

        library = new TagLibrary((document.Version ?? string.Empty).Trim(), types);
        return true;
    }
}
