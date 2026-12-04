using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Migraciones;

/// <summary>
/// <c>AdjuntosMensaje.IsInline</c> contra PostgreSQL real. La columna nace NOT NULL y con DEFAULT false, sin relleno: es
/// lo que deja a la ranura anterior de un relevo azul/verde insertar adjuntos sin conocerla, y lo que deja contando en la
/// lista y en el reparto todo adjunto guardado antes de la columna (lo garantiza ese DEFAULT; el test comprueba el DEFAULT, no siembra filas anteriores). Un DEFAULT true los escondería a todos.
/// </summary>
public class AnadeAdjuntoEnLineaTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly TenantActualAmbiental _tenantActual = new() { TenantId = Guid.NewGuid() };

    public async Task InitializeAsync()
    {
        await using var dbContext = CrearContexto();
        await dbContext.Database.MigrateAsync();
    }

    public async Task DisposeAsync() =>
        await BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    private CaeManagerDbContext CrearContexto()
    {
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(_tenantActual))
            .Options;

        return new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), _tenantActual);
    }

    [Fact]
    public async Task La_columna_nace_no_nula_y_en_falso_por_defecto()
    {
        await using var contexto = CrearContexto();

        var columna = await contexto.Database
            .SqlQueryRaw<string>(
                """
                SELECT is_nullable || '|' || data_type || '|' || COALESCE(column_default, '') AS "Value" FROM information_schema.columns
                WHERE table_schema = 'public' AND table_name = 'AdjuntosMensaje' AND column_name = 'IsInline'
                """)
            .SingleAsync();

        columna.Should().Be("NO|boolean|false");
    }
}
