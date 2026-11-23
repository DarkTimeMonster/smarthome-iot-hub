using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace SmartHome.DAL;

public class SmartHomeDbContextFactory : IDesignTimeDbContextFactory<SmartHomeDbContext>
{
    public SmartHomeDbContext CreateDbContext(string[] args)
    {
        var connStr = Environment.GetEnvironmentVariable("SMARTHOME_DB_CONNECTION")
            ?? "Host=localhost;Port=5432;Database=smarthome_db;Username=postgres;Password=1234";

        var optionsBuilder = new DbContextOptionsBuilder<SmartHomeDbContext>();
        optionsBuilder.UseNpgsql(connStr);
        return new SmartHomeDbContext(optionsBuilder.Options);
    }
}
