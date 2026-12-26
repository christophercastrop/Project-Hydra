using CaeManager.Domain.Common;
using CaeManager.Domain.RelacionesEmpresariales;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// Dos personas editan a la vez las Relaciones Empresariales de la misma Empresa. Cada contexto es un circuito: vive más que un
/// guardado y conserva en memoria lo que leyó. La carrera con dos conexiones de PostgreSQL y el índice único real la cubre
/// <c>FuenteUnicaRelacionEmpresarialTests</c> en la suite de integración.
/// </summary>
public class RelacionesEmpresarialesSimultaneasTests : IAsyncLifetime
{
    private static readonly DateTime Alta = new(2026, 1, 10, 8, 0, 0, DateTimeKind.Utc);

    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _proveedoraId = Guid.NewGuid();
    private readonly Guid _clienteId = Guid.NewGuid();
    private readonly SqliteConnection _conexion = new("Data Source=:memory:;Foreign Keys=False");
    private readonly ChoqueDelIndiceUnico _choque = new();
    private CaeManagerDbContext _circuito = null!;
    private CaeManagerDbContext _otraPersona = null!;

    public async Task InitializeAsync()
    {
        await _conexion.OpenAsync();
        _circuito = NuevoContexto(_choque);
        _otraPersona = NuevoContexto();

        // Solo la tabla que se prueba: el resto del modelo es de PostgreSQL.
        var guion = _circuito.Database.GenerateCreateScript();
        var inicio = guion.IndexOf("CREATE TABLE \"RelacionesEmpresariales\"", StringComparison.Ordinal);
        inicio.Should().BeGreaterThanOrEqualTo(0);
        var fin = guion.IndexOf("\n);", inicio, StringComparison.Ordinal) + 3;
        await _circuito.Database.ExecuteSqlRawAsync(guion[inicio..fin]);
    }

    public async Task DisposeAsync()
    {
        await _circuito.DisposeAsync();
        await _otraPersona.DisposeAsync();
        await _conexion.DisposeAsync();
    }

    [Fact]
    public async Task Volver_a_vincular_lo_que_otra_persona_cerro_crea_otra_relacion()
    {
        var repositorio = new RelacionEmpresarialRepository(_circuito);
        (await repositorio.AgregarSiNoVigenteAsync(_proveedoraId, _clienteId, Alta)).Should().BeTrue();
        await _circuito.SaveChangesAsync();
        await CerrarComoOtraPersonaAsync(Alta.AddDays(1));

        // El circuito sigue teniendo en memoria la suya, sin cerrar.
        (await repositorio.AgregarSiNoVigenteAsync(_proveedoraId, _clienteId, Alta.AddDays(2))).Should().BeTrue();
        await _circuito.SaveChangesAsync();

        var relaciones = await LeerAsync();
        relaciones.Should().HaveCount(2);
        relaciones.Should().ContainSingle(r => r.VigenciaHasta == null).Which.VigenciaDesde.Should().Be(Alta.AddDays(2));
    }

    [Fact]
    public async Task Dos_altas_del_mismo_par_en_un_guardado_crean_una_sola_relacion()
    {
        var repositorio = new RelacionEmpresarialRepository(_circuito);

        (await repositorio.AgregarSiNoVigenteAsync(_proveedoraId, _clienteId, Alta)).Should().BeTrue();
        (await repositorio.AgregarSiNoVigenteAsync(_proveedoraId, _clienteId, Alta)).Should().BeFalse();
        await _circuito.SaveChangesAsync();

        (await LeerAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task El_segundo_cierre_no_pisa_la_fecha_del_primero()
    {
        await AltaComoOtraPersonaAsync();
        var repositorio = new RelacionEmpresarialRepository(_circuito);
        (await repositorio.CerrarVigenteAsync(_proveedoraId, _clienteId, Alta.AddDays(5))).Should().BeTrue();

        // La otra persona confirma su cierre entre la lectura y el guardado de este circuito.
        await CerrarComoOtraPersonaAsync(Alta.AddDays(3));
        var guardar = () => _circuito.SaveChangesAsync();
        await guardar.Should().ThrowAsync<DbUpdateConcurrencyException>();

        (await LeerAsync()).Should().ContainSingle().Which.VigenciaHasta.Should().Be(Alta.AddDays(3));
        _circuito.ChangeTracker.HasChanges().Should().BeFalse("el cierre rechazado no se arrastra al siguiente guardado");
    }

    [Fact]
    public async Task Si_otra_persona_vincula_el_mismo_par_antes_del_guardado_se_conserva_la_suya_y_se_guarda_el_resto()
    {
        var otroClienteId = Guid.NewGuid();
        var repositorio = new RelacionEmpresarialRepository(_circuito);
        await repositorio.AgregarSiNoVigenteAsync(_proveedoraId, _clienteId, Alta.AddDays(1));
        await repositorio.AgregarSiNoVigenteAsync(_proveedoraId, otroClienteId, Alta.AddDays(1));
        _choque.AntesDeGuardar = AltaComoOtraPersonaAsync;

        await _circuito.SaveChangesAsync();

        var relaciones = await LeerAsync();
        relaciones.Should().HaveCount(2);
        relaciones.Single(r => r.ClienteId == _clienteId).VigenciaDesde.Should().Be(Alta, "la vigente es la que se guardó primero");
        relaciones.Should().ContainSingle(r => r.ClienteId == otroClienteId);
    }

    [Fact]
    public async Task El_alta_que_releva_a_una_relacion_cerrada_en_el_mismo_guardado_no_se_descarta()
    {
        await AltaComoOtraPersonaAsync();
        var repositorio = new RelacionEmpresarialRepository(_circuito);
        await repositorio.CerrarVigenteAsync(_proveedoraId, _clienteId, Alta.AddDays(5));
        _circuito.RelacionesEmpresariales.Add(RelacionEmpresarial.Crear(_proveedoraId, _clienteId, Alta.AddDays(5)));
        _choque.AntesDeGuardar = () => Task.CompletedTask;

        var guardar = () => _circuito.SaveChangesAsync();

        await guardar.Should().ThrowAsync<DbUpdateException>("ningún par está vigente por otra persona: no se pierde el alta en silencio");
        (await LeerAsync()).Should().ContainSingle().Which.VigenciaHasta.Should().BeNull();
    }

    [Fact]
    public async Task Un_choque_cuyo_par_no_esta_vigente_sigue_siendo_un_error()
    {
        var repositorio = new RelacionEmpresarialRepository(_circuito);
        await repositorio.AgregarSiNoVigenteAsync(_proveedoraId, _clienteId, Alta);
        _choque.AntesDeGuardar = () => Task.CompletedTask;

        var guardar = () => _circuito.SaveChangesAsync();

        await guardar.Should().ThrowAsync<DbUpdateException>();
        (await LeerAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Una_relacion_enmarcada_en_la_que_choca_no_se_guarda_sin_su_marco()
    {
        var marco = RelacionEmpresarial.Crear(_proveedoraId, _clienteId, Alta.AddDays(1));
        _circuito.RelacionesEmpresariales.Add(marco);
        _circuito.RelacionesEmpresariales.Add(RelacionEmpresarial.Crear(Guid.NewGuid(), _clienteId, Alta.AddDays(1), marco.Id));
        _choque.AntesDeGuardar = AltaComoOtraPersonaAsync;

        var guardar = () => _circuito.SaveChangesAsync();

        await guardar.Should().ThrowAsync<DbUpdateException>();
        (await LeerAsync()).Should().ContainSingle("solo está la de la otra persona");
    }

    [Theory]
    [InlineData(PostgresErrorCodes.UniqueViolation, "IX_RelacionesEmpresariales_ParActivo", true)]
    [InlineData(PostgresErrorCodes.UniqueViolation, "IX_RelacionesEmpresariales_TenantId_Id", false)]
    [InlineData(PostgresErrorCodes.UniqueViolation, null, false)]
    [InlineData(PostgresErrorCodes.ForeignKeyViolation, "IX_RelacionesEmpresariales_ParActivo", false)]
    public void Solo_el_indice_de_la_relacion_vigente_se_trata_como_ya_existente(string sqlState, string? restriccion, bool esperado) =>
        CaeManagerDbContext.EsRelacionVigenteYaExistente(ChoqueDelIndiceUnico.Choque(sqlState, restriccion)).Should().Be(esperado);

    private CaeManagerDbContext NuevoContexto(params IInterceptor[] interceptores) => new(
        new DbContextOptionsBuilder<CaeManagerDbContext>().UseSqlite(_conexion)
            .AddInterceptors([new SelloDeTenant(_tenantId), .. interceptores]).Options,
        new EphemeralDataProtectionProvider(),
        new TenantActualAmbiental { TenantId = _tenantId });

    private async Task AltaComoOtraPersonaAsync()
    {
        _otraPersona.RelacionesEmpresariales.Add(RelacionEmpresarial.Crear(_proveedoraId, _clienteId, Alta));
        await _otraPersona.SaveChangesAsync();
    }

    private async Task CerrarComoOtraPersonaAsync(DateTime cuando)
    {
        (await _otraPersona.RelacionesEmpresariales.SingleAsync(r => r.VigenciaHasta == null)).Cerrar(cuando);
        await _otraPersona.SaveChangesAsync();
    }

    private async Task<List<RelacionEmpresarial>> LeerAsync()
    {
        await using var lectura = NuevoContexto();
        return await lectura.RelacionesEmpresariales.AsNoTracking().ToListAsync();
    }

    private sealed class SelloDeTenant(Guid tenantId) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            foreach (var entrada in eventData.Context!.ChangeTracker.Entries<RelacionEmpresarial>().Where(e => e.State == EntityState.Added))
                entrada.Property(nameof(EntidadConTenant.TenantId)).CurrentValue = tenantId;
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>
    /// El primer guardado, después de que la otra persona guarde lo suyo, recibe el rechazo que daría PostgreSQL por el índice
    /// único; los siguientes siguen su curso.
    /// </summary>
    private sealed class ChoqueDelIndiceUnico : SaveChangesInterceptor
    {
        public Func<Task>? AntesDeGuardar { get; set; }

        public static DbUpdateException Choque(string sqlState, string? restriccion) =>
            new("Fallo al guardar", new PostgresException(
                "duplicate key value violates unique constraint", "ERROR", "ERROR", sqlState, constraintName: restriccion));

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (AntesDeGuardar is not { } antes)
                return result;
            AntesDeGuardar = null;
            await antes();
            throw Choque(PostgresErrorCodes.UniqueViolation, "IX_RelacionesEmpresariales_ParActivo");
        }
    }
}
