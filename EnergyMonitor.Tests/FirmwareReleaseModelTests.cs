using EnergyMonitor.Data;
using EnergyMonitor.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace EnergyMonitor.Tests;

/// <summary>
/// Guards the EF model against a shadow foreign key on FirmwareReleases.
///
/// The old mapping used <c>HasOne&lt;BoardType&gt;()</c>, which left the
/// <see cref="FirmwareRelease.BoardType"/> navigation unpaired. EF convention then added a
/// second relationship with a shadow FK named <c>BoardTypeId1</c>, so every query selected a
/// column the database does not have ("Invalid column name 'BoardTypeId1'") and the board
/// types page returned HTTP 500. The mapping must go through the navigation property.
/// </summary>
public class FirmwareReleaseModelTests
{
    private static AppDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase("firmware-release-model-" + Guid.NewGuid())
            .Options;
        return new AppDbContext(options);
    }

    [Fact]
    public void BoardTypeRelationship_UsesNavigationAndBoardTypeId()
    {
        using var db = CreateContext();
        var entity = db.Model.FindEntityType(typeof(FirmwareRelease))!;

        Assert.Null(entity.FindProperty("BoardTypeId1"));

        var fk = Assert.Single(
            entity.GetForeignKeys().Where(f => f.PrincipalEntityType.ClrType == typeof(BoardType)));

        Assert.Equal(nameof(FirmwareRelease.BoardTypeId), Assert.Single(fk.Properties).Name);
        Assert.Same(entity.FindNavigation(nameof(FirmwareRelease.BoardType)), fk.DependentToPrincipal);
    }
}
