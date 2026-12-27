using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;

namespace AdaStok.Infrastructure.Database;

internal static partial class SnakeCase
{
    [GeneratedRegex("(?<=[a-z0-9])(?=[A-Z])")]
    private static partial Regex WordBreak();

    public static string Of(string name) => WordBreak().Replace(name, "_").ToLowerInvariant();

    public static void NameColumns(ModelBuilder model)
    {
        foreach (var entity in model.Model.GetEntityTypes())
            foreach (var property in entity.GetProperties())
                property.SetColumnName(Of(property.Name));
    }
}
