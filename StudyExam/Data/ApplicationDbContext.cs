using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace StudyExam.Data;

public sealed class ApplicationDbContext(DbContextOptions<ApplicationDbContext> options) : IdentityDbContext<ApplicationUser>(options)
{
    public DbSet<Attempt> Attempts => Set<Attempt>();
    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.Entity<Attempt>().HasIndex(a => a.UserId).IsUnique().HasFilter("[Finished] = 0");
        builder.Entity<Attempt>().Property(a => a.Revision).IsConcurrencyToken();
    }
}

public sealed class Attempt
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string UserId { get; set; }
    public required string Mode { get; set; }
    public int Section { get; set; }
    public DateTime Started { get; set; } = DateTime.UtcNow;
    public DateTime? Deadline { get; set; }
    public bool Finished { get; set; }
    public int Revision { get; set; }
    public string Numbers { get; set; } = "[]";
    public string Answers { get; set; } = "[]";
    public string Essay { get; set; } = "";
}
