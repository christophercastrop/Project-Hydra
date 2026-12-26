using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Vehiculos.Commands.CrearVehiculo;
using CaeManager.Application.Vehiculos.Commands.EditarVehiculo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Vehiculos;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.IntegrationTests.Vehiculos;

/// <summary>
/// La matrícula de un Vehículo contra <c>IX_Vehiculos_TenantId_NumeroPlaca</c> de PostgreSQL, que incluye la papelera: alta
/// y edición con un Vehículo eliminado que se alcanza, que no se alcanza o de otro Tenant propietario, y dos altas a la vez.
/// </summary>
public class MatriculaEnPapeleraTests : IAsyncLifetime
{
    private const string Matricula = "1234ABC";
    private const string MensajeDuplicada = "Ya existe un vehículo con esta matrícula.";
    private const string MensajePapelera = "Ya existe un Vehículo con esa matrícula en la papelera. Un Administrador puede restaurarlo desde Auditoría.";

    private readonly string _conexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenant = Guid.NewGuid();
    private Guid _empresa;
    private Guid _otraEmpresa;
    private Guid _editado;

    public async Task InitializeAsync()
    {
        await using (var contexto = CrearContexto(_tenant))
            await contexto.Database.MigrateAsync();
        _empresa = await SembrarEmpresaAsync(_tenant, "Montajes Ficticios, S.L.", "B12345674");
        _otraEmpresa = await SembrarEmpresaAsync(_tenant, "Transportes Ficticios, S.A.", "A58818501");
        _editado = await SembrarVehiculoAsync(_tenant, _empresa, "9999ZZZ", eliminado: false);
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_conexion);

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task La_matricula_de_un_Vehiculo_eliminado_se_explica_segun_el_alcance_y_el_contexto_sigue_sirviendo(
        bool edicion, bool seAlcanza)
    {
        await SembrarVehiculoAsync(_tenant, seAlcanza ? _empresa : _otraEmpresa, Matricula, eliminado: true);
        await using var contexto = CrearContexto(_tenant);

        var resultado = await EnviarAsync(contexto, edicion, " 1234abc ");

        resultado.Error.Should().Be(Error.Crear("Vehiculo.MatriculaDuplicada", seAlcanza ? MensajePapelera : MensajeDuplicada));
        (await EnviarAsync(contexto, edicion, "5678DEF")).EsExitoso.Should().BeTrue();
        await using var lectura = CrearContexto(_tenant);
        (await lectura.Vehiculos.CountAsync(v => v.NumeroPlaca == "5678DEF")).Should().Be(1);
        (await lectura.Vehiculos.CountAsync(v => v.NumeroPlaca == Matricula)).Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Una_matricula_activa_se_compara_como_se_guarda(bool edicion)
    {
        await SembrarVehiculoAsync(_tenant, _otraEmpresa, Matricula, eliminado: false);
        await using var contexto = CrearContexto(_tenant);

        (await EnviarAsync(contexto, edicion, " 1234abc ")).Error
            .Should().Be(Error.Crear("Vehiculo.MatriculaDuplicada", MensajeDuplicada));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_misma_matricula_eliminada_en_otro_Tenant_propietario_no_impide_guardar(bool edicion)
    {
        var otro = Guid.NewGuid();
        await SembrarVehiculoAsync(otro, await SembrarEmpresaAsync(otro, "Ajena Ficticia, S.L.", "B12345674"), Matricula, eliminado: true);
        await using var contexto = CrearContexto(_tenant);

        (await EnviarAsync(contexto, edicion, Matricula)).EsExitoso.Should().BeTrue();
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    public async Task Una_matricula_registrada_a_la_vez_responde_como_duplicada_y_no_se_reintenta(
        bool edicion, bool otraEliminada, bool seAlcanza)
    {
        await using var contexto = CrearContexto(_tenant);
        var repositorio = new OtraOperacionTrasComprobar(new VehiculoRepository(contexto),
            () => SembrarVehiculoAsync(_tenant, seAlcanza ? _empresa : _otraEmpresa, Matricula, otraEliminada));

        var resultado = await EnviarAsync(contexto, edicion, Matricula, repositorio);

        resultado.Error.Should().Be(Error.Crear(
            "Vehiculo.MatriculaDuplicada", otraEliminada && seAlcanza ? MensajePapelera : MensajeDuplicada));
        (await contexto.SaveChangesAsync()).Should().Be(0);
        await using var lectura = CrearContexto(_tenant);
        (await lectura.Vehiculos.IgnoreQueryFilters().CountAsync(v => v.TenantId == _tenant && v.NumeroPlaca == Matricula)).Should().Be(1);
        (await lectura.Vehiculos.SingleAsync(v => v.Id == _editado)).NumeroPlaca.Should().Be("9999ZZZ");
    }

    private async Task<Result> EnviarAsync(
        CaeManagerDbContext contexto, bool edicion, string matricula, IVehiculoRepository? repositorio = null)
    {
        repositorio ??= new VehiculoRepository(contexto);
        var alcance = new AlcanceDatosServiceFalso(
            empresaIds: [_empresa], subcontrataIds: [], vehiculoIds: [_editado], empresaIdsParaGestion: [_empresa]);
        if (!edicion)
        {
            // Con el candado y la transacción reales: tras el choque del índice, PostgreSQL no admite más consultas en ella.
            var actual = new TenantActualAmbiental { TenantId = _tenant };
            var limite = new LimiteEmpresaPropia(contexto, actual, new AlertaOperativaInerte(),
                new CandadoEmpresaPropia(contexto, new TransaccionDeComando(contexto), actual));
            return await new CrearVehiculoCommandHandler(repositorio, contexto, alcance, contexto, limite, new InvalidadorAlcanceInerte())
                .Handle(new CrearVehiculoCommand(_empresa, null, "Furgoneta", "Transit", matricula), CancellationToken.None);
        }

        var version = await contexto.Vehiculos.Where(v => v.Id == _editado).Select(v => v.Version).SingleAsync();
        return await new EditarVehiculoCommandHandler(repositorio, alcance, contexto).Handle(
            new EditarVehiculoCommand(_editado, "Furgoneta", "Transit", matricula, version), CancellationToken.None);
    }

    private async Task<Guid> SembrarEmpresaAsync(Guid tenant, string razonSocial, string cif)
    {
        await using var contexto = CrearContexto(tenant);
        var empresa = new Empresa(razonSocial, cif);
        contexto.Empresas.Add(empresa);
        await contexto.SaveChangesAsync();
        return empresa.Id;
    }

    private async Task<Guid> SembrarVehiculoAsync(Guid tenant, Guid empresa, string matricula, bool eliminado)
    {
        await using var contexto = CrearContexto(tenant);
        var vehiculo = Vehiculo.DeEmpresa(empresa, "Camión", "Atego", matricula);
        if (eliminado)
            vehiculo.MarcarComoEliminado(Guid.NewGuid());
        contexto.Vehiculos.Add(vehiculo);
        await contexto.SaveChangesAsync();
        return vehiculo.Id;
    }

    private CaeManagerDbContext CrearContexto(Guid tenant)
    {
        var actual = new TenantActualAmbiental { TenantId = tenant };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_conexion, o => o.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(actual)).Options;
        return new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), actual);
    }

    /// <summary>Otra operación con la misma matrícula se guarda justo después de que esta la compruebe.</summary>
    private sealed class OtraOperacionTrasComprobar(VehiculoRepository interior, Func<Task> otraOperacion) : IVehiculoRepository
    {
        private bool _hecha;

        public Task<Vehiculo?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            interior.ObtenerPorIdAsync(id, cancellationToken);

        public Task<bool> ExisteConMatriculaAsync(string numeroPlaca, Guid? excluirId = null, CancellationToken cancellationToken = default) =>
            interior.ExisteConMatriculaAsync(numeroPlaca, excluirId, cancellationToken);

        public async Task<VehiculoEnPapelera?> ObtenerEnPapeleraAsync(
            string numeroPlaca, CancellationToken cancellationToken = default)
        {
            var eliminado = await interior.ObtenerEnPapeleraAsync(numeroPlaca, cancellationToken);
            if (!_hecha)
            {
                _hecha = true;
                await otraOperacion();
            }
            return eliminado;
        }

        public void Agregar(Vehiculo vehiculo) => interior.Agregar(vehiculo);

        public void QuitarConductor(VehiculoTrabajador conductor) => interior.QuitarConductor(conductor);
    }
}
