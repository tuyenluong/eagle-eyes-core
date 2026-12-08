using Microsoft.EntityFrameworkCore;

namespace EagleEyes.Data;

/// <summary>Placeholder database context. The model and migrations land with the first data card.</summary>
public sealed class EagleEyesDbContext(DbContextOptions<EagleEyesDbContext> options) : DbContext(options)
{
}
