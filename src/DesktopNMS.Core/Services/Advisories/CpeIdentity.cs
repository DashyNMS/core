using System.Collections.Immutable;
using System.Text;

namespace DesktopNMS.Core.Services.Advisories;

internal sealed record CpeIdentity(string Name, ImmutableArray<string> Fields)
{
    internal CpeProduct Product => new(Fields[0], Fields[1], Fields[2]);
    internal string Version => Fields[3];
    internal string Update => Fields[4];

    internal bool Describes(string release, string? update = null)
    {
        bool IsReported(string name) => name == release || "v" + name == release;
        if (!string.IsNullOrEmpty(update))
        {
            if (IsReported(Version) && Update == update)
            {
                return true;
            }

            if (Update is "*" or "-")
            {
                return Version == release + update || Version == release + "-" + update ||
                    "v" + Version == release + update || "v" + Version == release + "-" + update;
            }

            return false;
        }

        return Update is "*" or "-"
            ? IsReported(Version)
            : IsReported(Version + Update) || IsReported(Version + "-" + Update);
    }

    internal static CpeIdentity? Read(string? name)
    {
        const string prefix = "cpe:2.3:";
        if (name is null || !name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var fields = ImmutableArray.CreateBuilder<string>(11);
        var field = new StringBuilder();
        var escaped = false;
        foreach (var character in name.AsSpan(prefix.Length))
        {
            if (!escaped && character == ':')
            {
                fields.Add(field.ToString());
                field.Clear();
            }
            else if (!escaped && character == '\\')
            {
                escaped = true;
                continue;
            }
            else
            {
                field.Append(char.ToLowerInvariant(character));
            }

            escaped = false;
        }

        fields.Add(field.ToString());
        if (escaped || fields.Count != 11 || fields.Any(string.IsNullOrEmpty))
        {
            return null;
        }

        return new CpeIdentity(name, fields.MoveToImmutable());
    }
}

/// <param name="Inferred">
/// NVD's dictionary doesn't list the release, so NVD can't say which ranges contain it and
/// <see cref="AdvisoryMatcher"/> compares the version itself.
/// </param>
internal sealed record NvdApplicability(
    string CpeName, ImmutableHashSet<Guid> Included, ImmutableHashSet<Guid> Excluded, bool Inferred = false);
