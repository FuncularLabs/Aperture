using Aperture.Core.Library;

namespace Aperture.Core.Tests.Support;

/// <summary>
/// What the library's items table holds, read straight from it: what a delete left there, before the library's own reads
/// (which keep a busy delete's files out: 0.9.3 review round 2) have their say.
/// </summary>
public static class DbRows
{
    public static bool Has(LibraryService library, string fileName)
    {
        using var conn = library.Database.OpenMetadata();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM items WHERE file_name = @name;";
        cmd.Parameters.AddWithValue("@name", fileName);
        return Convert.ToInt64(cmd.ExecuteScalar()) > 0;
    }
}
