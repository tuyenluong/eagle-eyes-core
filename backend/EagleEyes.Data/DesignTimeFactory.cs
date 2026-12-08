using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace EagleEyes.Data;

/// <summary>Used by <c>dotnet ef</c> only. The bundle overrides the connection with <c>--connection</c>.</summary>
public sealed class DesignTimeFactory : IDesignTimeDbContextFactory<EagleEyesDbContext>
{
    public EagleEyesDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<EagleEyesDbContext>().UseSqlite("Data Source=design-time.db").Options);
}
