using System;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AntarusPoFinder.Contracts;

[JsonConverter(typeof(ArtifactRoleConverter))]
public enum ArtifactRole
{
    Psl = 1,
    Lfs,
    Zop,
    Hmi,
    Instruction,
    IoMap,
    Modbus
}

// Порядок значений enum можно менять без согласования с другой программой.
// Числа в JSON не принимаем, иначе при перестановке файл может сменить роль.
public sealed class ArtifactRoleConverter : JsonConverter<ArtifactRole>
{
    internal static string Name(ArtifactRole role) => role switch
    {
        ArtifactRole.Psl => "psl",
        ArtifactRole.Lfs => "lfs",
        ArtifactRole.Zop => "zop",
        ArtifactRole.Hmi => "hmi",
        ArtifactRole.Instruction => "instruction",
        ArtifactRole.IoMap => "iomap",
        ArtifactRole.Modbus => "modbus",
        _ => throw new JsonException("Неизвестная роль файла.")
    };

    public override ArtifactRole Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            foreach (ArtifactRole role in Enum.GetValues(typeof(ArtifactRole)))
                if (reader.ValueTextEquals(Name(role)))
                    return role;
        }

        throw new JsonException("Неизвестная роль файла.");
    }

    public override void Write(Utf8JsonWriter writer, ArtifactRole value, JsonSerializerOptions options)
        => writer.WriteStringValue(Name(value));
}
