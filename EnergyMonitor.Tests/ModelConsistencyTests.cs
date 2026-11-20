using EnergyMonitor.Data;
using EnergyMonitor.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace EnergyMonitor.Tests;

/// <summary>
/// Guards the EF model against schema drift that only shows up on a *clean* database.
///
/// The application creates its tables with hand-written DDL, so a broken model can stay hidden
/// in production while <c>EnsureCreated</c> on a fresh database fails. That is exactly what
/// happened with <c>ConsumerTypes.Code</c>: without an explicit length EF made the principal key
/// nvarchar(450) and the dependent key nvarchar(20), and SQL Server refused the foreign key.
/// The opt-in SQL integration test surfaced it; this test keeps it from coming back without a
/// database.
/// </summary>
public class ModelConsistencyTests
{
    private static AppDbContext NewContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase("model-consistency-" + Guid.NewGuid())
            .Options;
        return new AppDbContext(options);
    }

    [Fact]
    public void ConsumerTypeKey_MatchesForeignKeyColumnLength()
    {
        using var db = NewContext();
        var model = db.Model;

        var principal = model.FindEntityType(typeof(ConsumerType))!
            .FindProperty(nameof(ConsumerType.Code))!;
        var dependent = model.FindEntityType(typeof(ConsumerTypeYearlyConfig))!
            .FindProperty(nameof(ConsumerTypeYearlyConfig.ConsumerTypeCode))!;

        Assert.Equal(20, principal.GetMaxLength());
        Assert.Equal(principal.GetMaxLength(), dependent.GetMaxLength());
    }

    [Fact]
    public void ConsumerTypeForeignKey_UsesThePrincipalKey()
    {
        using var db = NewContext();

        var foreignKey = db.Model.FindEntityType(typeof(ConsumerTypeYearlyConfig))!
            .GetForeignKeys()
            .Single(fk => fk.PrincipalEntityType.ClrType == typeof(ConsumerType));

        var principalKey = foreignKey.PrincipalKey.Properties.Single();

        Assert.Equal(nameof(ConsumerType.Code), principalKey.Name);
        Assert.Equal(
            nameof(ConsumerTypeYearlyConfig.ConsumerTypeCode),
            Assert.Single(foreignKey.Properties).Name);
    }
}
