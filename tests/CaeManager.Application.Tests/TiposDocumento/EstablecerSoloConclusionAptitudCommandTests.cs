using CaeManager.Application.Common;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.TiposDocumento.Commands.EstablecerSoloConclusionAptitud;
using CaeManager.Application.TiposDocumento.Queries.ObtenerTipoDocumentoPorId;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Plataforma;
using FluentAssertions;
using FluentValidation.TestHelper;
using Xunit;

namespace CaeManager.Application.Tests.TiposDocumento;

/// <summary>
/// La marca «solo conclusión de aptitud» la pone y la quita solo un Administrador con cuenta en el propio Tenant
/// (B9-2, Chris, 2026-12-03), y la pantalla lee con el mismo criterio si puede ofrecer el cambio. Aquí se prueba el
/// handler sin el pipeline: la barrera es suya. La auditoría se prueba en integración (<c>AuditoriaConIdentidadDualTests</c>).
/// </summary>
public class EstablecerSoloConclusionAptitudCommandTests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly Guid TenantOperadorCaeExterno = Guid.NewGuid();
    private static readonly Guid Usuario = Guid.NewGuid();

    /// <summary>Quién actúa. Por defecto, un Administrador con cuenta en el propio Tenant.</summary>
    private sealed record Quien(
        Guid? TenantActual, Guid? TenantOrigen, Guid? UsuarioId, Guid? AdministradorEnBaseDe,
        bool SesionPrivilegiada = false, Guid? Simulado = null, string Rol = "Administrador");

    private static readonly Quien AdministradorPropio = new(Tenant, Tenant, Usuario, Tenant);

    public static TheoryData<string> SinAutoridad => new(Rechazados.Keys);

    private static readonly Dictionary<string, Quien> Rechazados = new()
    {
        ["Gestor CAE del propio Tenant"] = AdministradorPropio with { AdministradorEnBaseDe = null, Rol = "GestorCae" },
        ["Administrador degradado con la sesión abierta"] = AdministradorPropio with { AdministradorEnBaseDe = null },
        ["Administrador de un Operador CAE externo"] =
            AdministradorPropio with { TenantOrigen = TenantOperadorCaeExterno, AdministradorEnBaseDe = TenantOperadorCaeExterno },
        // Aísla el Tenant de origen: aunque la base lo diera por Administrador del Tenant actual, su cuenta es de otro.
        ["cuenta de otro Tenant dada por Administrador en base"] = AdministradorPropio with { TenantOrigen = TenantOperadorCaeExterno },
        ["Sesión Privilegiada"] = AdministradorPropio with { SesionPrivilegiada = true },
        ["impersonación"] = AdministradorPropio with { Simulado = Usuario },
        ["sin Tenant actual"] = AdministradorPropio with { TenantActual = null, TenantOrigen = null },
        ["otro usuario que no es Administrador"] = AdministradorPropio with { UsuarioId = Guid.NewGuid() },
        ["sin usuario"] = AdministradorPropio with { UsuarioId = null },
    };

    [Fact]
    public async Task El_Administrador_con_cuenta_propia_pone_y_quita_la_marca()
    {
        var tipo = TipoDe(Tenant);
        var unidad = new UnitOfWorkFalso();

        (await Manejador(AdministradorPropio, tipo, unidad).Handle(new(tipo.Id, true), default)).EsExitoso.Should().BeTrue();
        tipo.SoloConclusionAptitud.Should().BeTrue();

        (await Manejador(AdministradorPropio, tipo, unidad).Handle(new(tipo.Id, false), default)).EsExitoso.Should().BeTrue();
        tipo.SoloConclusionAptitud.Should().BeFalse();
        unidad.VecesGuardado.Should().Be(2);
    }

    [Theory]
    [MemberData(nameof(SinAutoridad))]
    public async Task Nadie_mas_pone_la_marca_ni_la_quita(string caso)
    {
        foreach (var marcada in new[] { false, true })
        {
            var tipo = TipoDe(Tenant);
            tipo.EstablecerSoloConclusionAptitud(marcada);
            var unidad = new UnitOfWorkFalso();

            var resultado = await Manejador(Rechazados[caso], tipo, unidad).Handle(new(tipo.Id, !marcada), default);

            resultado.Error.Should().Be(AutoridadSoloConclusionAptitud.SoloAdministradorConCuentaPropia);
            tipo.SoloConclusionAptitud.Should().Be(marcada);
            unidad.VecesGuardado.Should().Be(0);
        }
    }

    [Fact]
    public async Task Un_tipo_de_otro_Tenant_responde_como_inexistente_y_no_cambia()
    {
        var ajeno = TipoDe(Guid.NewGuid());
        var unidad = new UnitOfWorkFalso();

        var deOtroTenant = await Manejador(AdministradorPropio, ajeno, unidad).Handle(new(ajeno.Id, true), default);
        var inexistente = await Manejador(AdministradorPropio, ajeno, unidad).Handle(new(Guid.NewGuid(), true), default);

        deOtroTenant.Error.Should().Be(EstablecerSoloConclusionAptitudCommandHandler.NoEncontrado);
        inexistente.Error.Should().Be(deOtroTenant.Error);
        ajeno.SoloConclusionAptitud.Should().BeFalse();
        unidad.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData(SensibilidadDocumental.SinDatosPersonales)]
    [InlineData(SensibilidadDocumental.DatosPersonales)]
    public async Task Un_tipo_que_no_es_de_salud_se_rechaza_con_su_motivo(SensibilidadDocumental sensibilidad)
    {
        var tipo = TipoDe(Tenant, sensibilidad: sensibilidad);
        var unidad = new UnitOfWorkFalso();

        var resultado = await Manejador(AdministradorPropio, tipo, unidad).Handle(new(tipo.Id, true), default);

        resultado.Error.Should().Be(EstablecerSoloConclusionAptitudCommandHandler.NoEsDeSalud);
        unidad.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData(AmbitoAplicacion.Cliente)]
    [InlineData(AmbitoAplicacion.Empresa)]
    [InlineData(AmbitoAplicacion.Vehiculo)]
    [InlineData(AmbitoAplicacion.Proyecto)]
    public async Task Un_tipo_que_no_es_de_Trabajador_se_rechaza_con_su_motivo(AmbitoAplicacion ambito)
    {
        var tipo = TipoDe(Tenant, ambito);
        var unidad = new UnitOfWorkFalso();

        var resultado = await Manejador(AdministradorPropio, tipo, unidad).Handle(new(tipo.Id, true), default);

        resultado.Error.Should().Be(EstablecerSoloConclusionAptitudCommandHandler.NoEsDeTrabajador);
        unidad.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData(SensibilidadDocumental.DatosPersonales, AmbitoAplicacion.Trabajador)]
    [InlineData(SensibilidadDocumental.CategoriaEspecialSalud, AmbitoAplicacion.Empresa)]
    public async Task Quitar_la_marca_se_admite_aunque_el_tipo_ya_no_la_admitiera(SensibilidadDocumental sensibilidad, AmbitoAplicacion ambito)
    {
        var tipo = TipoDe(Tenant, ambito, sensibilidad);

        (await Manejador(AdministradorPropio, tipo, new UnitOfWorkFalso()).Handle(new(tipo.Id, false), default)).EsExitoso.Should().BeTrue();
    }

    [Fact]
    public void El_validador_exige_el_tipo()
    {
        var validador = new EstablecerSoloConclusionAptitudCommandValidator();

        validador.TestValidate(new EstablecerSoloConclusionAptitudCommand(Guid.Empty, true)).IsValid.Should().BeFalse();
        validador.TestValidate(new EstablecerSoloConclusionAptitudCommand(Guid.NewGuid(), true)).IsValid.Should().BeTrue();
    }

    // ── Lo que lee la pantalla ──

    [Theory]
    [InlineData(SensibilidadDocumental.CategoriaEspecialSalud, AmbitoAplicacion.Trabajador, true)]
    [InlineData(SensibilidadDocumental.DatosPersonales, AmbitoAplicacion.Trabajador, false)]
    [InlineData(SensibilidadDocumental.SinDatosPersonales, AmbitoAplicacion.Trabajador, false)]
    [InlineData(SensibilidadDocumental.CategoriaEspecialSalud, AmbitoAplicacion.Empresa, false)]
    public async Task La_lectura_dice_si_el_tipo_admite_la_marca_igual_que_el_dominio(
        SensibilidadDocumental sensibilidad, AmbitoAplicacion ambito, bool admite)
    {
        var tipo = TipoDe(Tenant, ambito, sensibilidad);

        var detalle = await Leer(AdministradorPropio, tipo);

        detalle.AdmiteSoloConclusionAptitud.Should().Be(admite);
        detalle.PuedeCambiarSoloConclusionAptitud.Should().Be(admite);
        detalle.SoloConclusionAptitud.Should().BeFalse();
        var poner = () => tipo.EstablecerSoloConclusionAptitud(true);
        if (admite) poner.Should().NotThrow();
        else poner.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task La_lectura_devuelve_la_marca_puesta()
    {
        var tipo = TipoDe(Tenant);
        tipo.EstablecerSoloConclusionAptitud(true);

        (await Leer(AdministradorPropio, tipo)).SoloConclusionAptitud.Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(SinAutoridad))]
    public async Task A_quien_no_puede_cambiarla_la_lectura_se_lo_dice_sin_ocultar_la_marca(string caso)
    {
        var tipo = TipoDe(Tenant);
        tipo.EstablecerSoloConclusionAptitud(true);

        var detalle = await Leer(Rechazados[caso], tipo);

        detalle.PuedeCambiarSoloConclusionAptitud.Should().BeFalse();
        detalle.AdmiteSoloConclusionAptitud.Should().BeTrue();
        detalle.SoloConclusionAptitud.Should().BeTrue();
    }

    // ── Dobles ──

    private static TipoDocumento TipoDe(
        Guid tenantId, AmbitoAplicacion ambito = AmbitoAplicacion.Trabajador,
        SensibilidadDocumental sensibilidad = SensibilidadDocumental.CategoriaEspecialSalud)
    {
        var tipo = new TipoDocumento("Certificado de aptitud", 12, true, 1, ambito, sensibilidad: sensibilidad);
        typeof(EntidadConTenant).GetProperty(nameof(EntidadConTenant.TenantId))!.SetValue(tipo, tenantId);
        return tipo;
    }

    private static EstablecerSoloConclusionAptitudCommandHandler Manejador(Quien quien, TipoDocumento tipo, UnitOfWorkFalso unidad) =>
        new(Sesion(quien), Actor(quien), new TenantActualFijo(quien.TenantActual), Cuenta(quien), new AdministradorFalso(quien.AdministradorEnBaseDe),
            new TiposFalsos(tipo), unidad);

    private static async Task<TipoDocumentoDetalleDto> Leer(Quien quien, TipoDocumento tipo)
    {
        var tipos = new TiposDocumentoQueryContextFalso();
        tipos.ListaTiposDocumento.Add(tipo);
        return (await new ObtenerTipoDocumentoPorIdQueryHandler(tipos, PoliticaNotaInternaPruebas.Con(quien.Rol), Sesion(quien), Actor(quien),
                new TenantActualFijo(quien.TenantActual), Cuenta(quien), new AdministradorFalso(quien.AdministradorEnBaseDe))
            .Handle(new ObtenerTipoDocumentoPorIdQuery(tipo.Id), default))!;
    }

    /// <summary>Para quien prueba otra cosa de la misma lectura: un Gestor CAE del Tenant, que no puede cambiar la marca.</summary>
    internal static ObtenerTipoDocumentoPorIdQueryHandler LectorDeUnGestorCae(ITiposDocumentoQueryContext tipos)
    {
        var quien = Rechazados["Gestor CAE del propio Tenant"];
        return new(tipos, PoliticaNotaInternaPruebas.Con(quien.Rol), Sesion(quien), Actor(quien), new TenantActualFijo(quien.TenantActual),
            Cuenta(quien), new AdministradorFalso(quien.AdministradorEnBaseDe));
    }

    private static CurrentUserServiceFalso Cuenta(Quien quien) => new(quien.UsuarioId, quien.Rol, quien.TenantOrigen);

    private static ActorAuditoriaFijoFalso Actor(Quien quien) => new(quien.Simulado is { } simulado
        ? new ActorAuditoria(Guid.NewGuid(), simulado, TipoViaAcceso.Normal, null)
        : ActorAuditoria.Normal(quien.UsuarioId));

    private static SesionPrivilegiadaFija Sesion(Quien quien) => new(quien.SesionPrivilegiada
        ? new SesionPrivilegiadaActiva(Guid.NewGuid(), Guid.NewGuid(), Tenant, default(CapacidadPrivilegio), null)
        : null);

    private sealed class SesionPrivilegiadaFija(SesionPrivilegiadaActiva? sesion) : ISesionPrivilegiadaActual
    {
        // Solo vale la revalidada: una lectura memoizada diría «sin sesión».
        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(null);
        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) => Task.FromResult(sesion);
    }

    private sealed class AdministradorFalso(Guid? tenantDelAdministrador) : IAdministradorDelTenantPropietario
    {
        public Task<bool> EsAdministradorEnBaseAsync(Guid usuarioId, Guid tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult(usuarioId == Usuario && tenantDelAdministrador == tenantId);
    }

    private sealed class TenantActualFijo(Guid? tenantId) : ITenantActual
    {
        public Guid? TenantId => tenantId;
    }

    private sealed class TiposFalsos(TipoDocumento tipo) : ITipoDocumentoRepository
    {
        // La instancia rastreada puede ser vieja: con ella, quitar la marca que otra sesión puso no escribiría nada. Que la
        // lectura actualizada la refresca se mide contra PostgreSQL en LecturasActualizadasBajoElCandadoTests.
        public Task<TipoDocumento?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("La marca se cambia sobre la lectura actualizada.");
        public Task<TipoDocumento?> ObtenerPorIdActualizadoAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult<TipoDocumento?>(id == tipo.Id ? tipo : null);
        public Task<bool> ExisteConNombreAsync(string nombre, Guid? excluirId = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);
        public void Agregar(TipoDocumento tipoDocumento) { }
    }
}
