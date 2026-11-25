using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Heimdall.Shared.Data.Configurations;

/// <summary>Maps a <c>List&lt;string&gt;</c> property to a jsonb column holding a JSON array.</summary>
internal static class JsonStringListMapping
{
    private static readonly ValueComparer<List<string>> Comparer = new(
        (a, b) => (a ?? new List<string>()).SequenceEqual(b ?? new List<string>()),
        v => v.Aggregate(0, (hash, item) => HashCode.Combine(hash, item.GetHashCode())),
        v => v.ToList());

    public static void Configure<T>(EntityTypeBuilder<T> builder, string property) where T : class
    {
        builder.Property<List<string>>(property)
            .HasConversion(
                v => System.Text.Json.JsonSerializer.Serialize(v, (System.Text.Json.JsonSerializerOptions?)null),
                v => System.Text.Json.JsonSerializer.Deserialize<List<string>>(v, (System.Text.Json.JsonSerializerOptions?)null) ?? new List<string>(),
                Comparer)
            .HasColumnType("jsonb");
    }
}
