using CaeManager.Application.Common;
using CaeManager.Application.Trabajadores.Commands.CorregirDocumentoIdentidadTrabajador;
using CaeManager.Application.Trabajadores.Commands.CrearTrabajador;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CaeManager.IntegrationTests.Trabajadores;

/// <summary>
/// El documento de identidad de un Trabajador contra <c>IX_Trabajadores_TenantId_Dni</c> de PostgreSQL, que incluye la
/// papelera: alta y corrección, con el alcance del Tenant entero y con uno acotado, y dos altas a la vez.
/// </summary>
public class DocumentoIdentidadEnPapeleraTests : IAsyncLifetime
{
    private const string Documento = "12345678Z";
    private const string OtroDocumento = "00000000T";
    private const string MensajePapelera = "Ya existe un Trabajador con ese documento en la papelera. Un Administrador puede restaurarlo desde Auditoría.";
    private const string MensajeAlta = "Ya existe un trabajador con este DNI.";
    private const string MensajeCorreccion = "Ya existe un trabajador con este documento de identidad.";

    private readonly string _conexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenant = Guid.NewGuid();
    private Guid _empresa;

    public async Task InitializeAsync()
    {
        await using (var contexto = CrearContexto(_tenant))
            await contexto.Database.MigrateAsync();
        _empresa = await SembrarEmpresaAsync(_tenant);
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_conexion);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Volver_a_dar_de_alta_un_documento_eliminado_se_explica_y_el_contexto_sigue_sirviendo(bool tenantEntero)
    {
        await using var contexto = CrearContexto(_tenant);
        var alta = await CrearAsync(contexto, Alcance(tenantEntero), Documento);
        var trabajador = await contexto.Trabajadores.SingleAsync(t => t.Id == alta.Valor);
        trabajador.MarcarComoEliminado(Guid.NewGuid());
        await contexto.SaveChangesAsync();

        var repetida = await CrearAsync(contexto, Alcance(tenantEntero), "12.345.678-z");

        repetida.Error.Codigo.Should().Be("Trabajador.DniDuplicado");
        repetida.Error.Mensaje.Should().Be(tenantEntero ? MensajePapelera : MensajeAlta);
        (await CrearAsync(contexto, Alcance(tenantEntero), OtroDocumento)).EsExitoso.Should().BeTrue();
        await using var lectura = CrearContexto(_tenant);
        (await lectura.Trabajadores.Select(t => t.Dni).ToListAsync()).Should().Equal(OtroDocumento);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Corregir_un_documento_al_de_un_Trabajador_eliminado_se_explica_y_no_cambia_la_ficha(bool tenantEntero)
    {
        await SembrarEliminadoAsync(_tenant, _empresa);
        await using var contexto = CrearContexto(_tenant);
        var alta = await CrearAsync(contexto, Alcance(tenantEntero), OtroDocumento);

        var resultado = await new CorregirDocumentoIdentidadTrabajadorCommandHandler(
                new TrabajadorRepository(contexto), Alcance(tenantEntero), contexto)
            .Handle(new CorregirDocumentoIdentidadTrabajadorCommand(
                alta.Valor, Documento, (await contexto.Trabajadores.SingleAsync(t => t.Id == alta.Valor)).Version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Trabajador.DniDuplicado");
        resultado.Error.Mensaje.Should().Be(tenantEntero ? MensajePapelera : MensajeCorreccion);
        await using var lectura = CrearContexto(_tenant);
        (await lectura.Trabajadores.SingleAsync()).Dni.Should().Be(OtroDocumento);
    }

    [Fact]
    public async Task El_mismo_documento_eliminado_en_otro_Tenant_propietario_no_impide_el_alta()
    {
        var otro = Guid.NewGuid();
        await SembrarEliminadoAsync(otro, await SembrarEmpresaAsync(otro));
        await using var contexto = CrearContexto(_tenant);

        (await CrearAsync(contexto, Alcance(tenantEntero: true), Documento)).EsExitoso.Should().BeTrue();
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)] // dentro de la transacción de quien llama, que sigue sirviendo
    public async Task De_dos_altas_a_la_vez_la_segunda_responde_como_duplicada_y_no_se_reintenta(
        bool ganadoraEliminada, bool tenantEntero, bool enTransaccion)
    {
        await using var perdedora = CrearContexto(_tenant);
        await using var transaccion = enTransaccion ? await perdedora.Database.BeginTransactionAsync() : null;
        var repositorio = new OtraAltaTrasComprobar(new TrabajadorRepository(perdedora), () => ganadoraEliminada
            ? SembrarEliminadoAsync(_tenant, _empresa)
            : SembrarActivoAsync(_tenant, _empresa));

        var resultado = await CrearAsync(perdedora, Alcance(tenantEntero), Documento, repositorio);

        resultado.Error.Codigo.Should().Be("Trabajador.DniDuplicado");
        resultado.Error.Mensaje.Should().Be(ganadoraEliminada && tenantEntero ? MensajePapelera : MensajeAlta);
        (await perdedora.SaveChangesAsync()).Should().Be(0);
        (await CrearAsync(perdedora, Alcance(tenantEntero), OtroDocumento)).EsExitoso.Should().BeTrue();
        if (transaccion is not null)
            await transaccion.CommitAsync();
        await using var lectura = CrearContexto(_tenant);
        (await lectura.Trabajadores.CountAsync(t => t.Dni == OtroDocumento)).Should().Be(1);
        (await lectura.Trabajadores.IgnoreQueryFilters().CountAsync(t => t.TenantId == _tenant && t.Dni == Documento)).Should().Be(1);
    }

    [Fact]
    public async Task El_choque_conserva_la_excepcion_de_la_base_para_quien_ya_la_trata()
    {
        await SembrarEliminadoAsync(_tenant, _empresa);
        await using var contexto = CrearContexto(_tenant);
        contexto.Trabajadores.Add(Trabajador.DeEmpresa(_empresa, "Otra", "Persona", Documento));

        var error = await FluentActions.Awaiting(() => contexto.SaveChangesAsync())
            .Should().ThrowAsync<IdentidadDuplicadaException>();

        error.Which.Identidad.Should().Be(IdentidadUnica.DocumentoTrabajador);
        var causa = error.Which.InnerException.Should().BeOfType<PostgresException>().Which;
        causa.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);
        causa.Data["TableName"].Should().Be("Trabajadores");
        causa.Data["ConstraintName"].Should().Be("IX_Trabajadores_TenantId_Dni");
        contexto.ChangeTracker.HasChanges().Should().BeFalse();
    }

    private AlcanceDatosServiceFalso Alcance(bool tenantEntero) => tenantEntero
        ? new AlcanceDatosServiceFalso()
        : new AlcanceDatosServiceFalso(empresaIds: [_empresa], empresaIdsParaGestion: [_empresa]);

    private Task<Result<Guid>> CrearAsync(
        CaeManagerDbContext contexto, AlcanceDatosServiceFalso alcance, string documento, ITrabajadorRepository? repositorio = null) =>
        new CrearTrabajadorCommandHandler(repositorio ?? new TrabajadorRepository(contexto), contexto,
                new CatalogoTrabajadoresEmpresaRepository(contexto), alcance, contexto)
            .Handle(new CrearTrabajadorCommand(_empresa, null, "Paula", "Campos", documento, null, null, null), CancellationToken.None);

    private async Task<Guid> SembrarEmpresaAsync(Guid tenant)
    {
        await using var contexto = CrearContexto(tenant);
        var empresa = new Empresa("Montajes Ficticios, S.L.", "B12345674");
        contexto.Empresas.Add(empresa);
        await contexto.SaveChangesAsync();
        return empresa.Id;
    }

    private async Task SembrarActivoAsync(Guid tenant, Guid empresa)
    {
        await using var contexto = CrearContexto(tenant);
        contexto.Trabajadores.Add(Trabajador.DeEmpresa(empresa, "Primera", "Persona", Documento));
        await contexto.SaveChangesAsync();
    }

    private async Task SembrarEliminadoAsync(Guid tenant, Guid empresa)
    {
        await using var contexto = CrearContexto(tenant);
        var trabajador = Trabajador.DeEmpresa(empresa, "Primera", "Persona", Documento);
        trabajador.MarcarComoEliminado(Guid.NewGuid());
        contexto.Trabajadores.Add(trabajador);
        await contexto.SaveChangesAsync();
    }

    private CaeManagerDbContext CrearContexto(Guid tenant)
    {
        var actual = new TenantActualAmbiental { TenantId = tenant };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_conexion, o => o.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(actual)).Options;
        return new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), actual);
    }

    /// <summary>Otra alta con el mismo documento se guarda justo después de que esta lo compruebe.</summary>
    private sealed class OtraAltaTrasComprobar(TrabajadorRepository interior, Func<Task> otraAlta) : ITrabajadorRepository
    {
        private bool _hecha;

        public Task<Trabajador?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            interior.ObtenerPorIdAsync(id, cancellationToken);

        public Task<IReadOnlyList<Trabajador>> ListarConIdentidadActualizadosAsync(CancellationToken cancellationToken = default) =>
            interior.ListarConIdentidadActualizadosAsync(cancellationToken);

        public Task<bool> ExisteConDniAsync(string dni, Guid? excluirId = null, CancellationToken cancellationToken = default) =>
            interior.ExisteConDniAsync(dni, excluirId, cancellationToken);

        public async Task<IReadOnlySet<string>> ObtenerDnisEnPapeleraAsync(
            IReadOnlyCollection<string> dnis, CancellationToken cancellationToken = default)
        {
            var enPapelera = await interior.ObtenerDnisEnPapeleraAsync(dnis, cancellationToken);
            if (!_hecha)
            {
                _hecha = true;
                await otraAlta();
            }
            return enPapelera;
        }

        public void Agregar(Trabajador trabajador) => interior.Agregar(trabajador);
    }
}
