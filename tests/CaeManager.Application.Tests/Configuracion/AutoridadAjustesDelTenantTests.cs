using CaeManager.Application.Common;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Configuracion.Commands.ActualizarConfiguracionOperativa;
using CaeManager.Application.Configuracion.Commands.ActualizarEstadoAutomatizacion;
using CaeManager.Application.Configuracion.Commands.ActualizarParametroSistema;
using CaeManager.Application.Configuracion.Commands.ActualizarPresupuestoIa;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Domain.Configuracion;
using FluentAssertions;

namespace CaeManager.Application.Tests.Configuracion;

/// <summary>
/// Los ajustes de todo el Tenant que se editan en <c>/configuracion</c> los cambia solo el Administrador, y la guarda
/// está en el handler, no solo en la puerta de la página (ASVS 4.0.3 V4.1.1, V4.1.3). Gestor CAE, Dirección CAE y
/// Coordinador CAE pasan <c>AutorizacionEscrituraBehavior</c>, así que aquí tienen que fallar; Consulta y un rol
/// efectivo nulo (Sesión Privilegiada de un Actor de Plataforma TALVEG, asignación revocada) también. El rol que se
/// pregunta es el efectivo: el doble solo implementa <c>ObtenerRolEfectivoAsync</c> con el valor del caso, y el de
/// origen lanza, para que una guarda que leyera el rol de Identity se viera aquí.
/// </summary>
public class AutoridadAjustesDelTenantTests
{
    public static TheoryData<string?> RolesSinPermiso() =>
        new() { "GestorCae", "DireccionCae", "CoordinadorCae", "Consulta", "Cliente", null };

    // ---- ActualizarParametroSistemaCommand ----

    [Theory]
    [MemberData(nameof(RolesSinPermiso))]
    public async Task Umbrales_quien_no_es_Administrador_no_los_cambia(string? rol)
    {
        var parametros = new ParametroSistema(30, 15);
        var unidad = new UnitOfWorkFalso();

        var resultado = await new ActualizarParametroSistemaCommandHandler(
                new UsuarioConRolEfectivo(rol), new ParametrosFalsos(parametros), unidad)
            .Handle(new ActualizarParametroSistemaCommand(60, 20), default);

        resultado.Error.Should().Be(AutoridadAjustesDelTenant.SoloAdministrador);
        parametros.UmbralAmbarDias.Should().Be(30);
        parametros.UmbralRojoDias.Should().Be(15);
        unidad.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Umbrales_el_Administrador_los_cambia()
    {
        var parametros = new ParametroSistema(30, 15);
        var unidad = new UnitOfWorkFalso();

        var resultado = await new ActualizarParametroSistemaCommandHandler(
                new UsuarioConRolEfectivo("Administrador"), new ParametrosFalsos(parametros), unidad)
            .Handle(new ActualizarParametroSistemaCommand(60, 20), default);

        resultado.EsExitoso.Should().BeTrue();
        parametros.UmbralAmbarDias.Should().Be(60);
        parametros.UmbralRojoDias.Should().Be(20);
        unidad.VecesGuardado.Should().Be(1);
    }

    // ---- ActualizarConfiguracionOperativaCommand ----

    private static ActualizarConfiguracionOperativaCommand JornadaNueva() =>
        new(new TimeOnly(7, 0), new TimeOnly(15, 0), 140, MedicionTiempoActiva: true, 300, ExcluirFueraDeJornadaEnMetricas: false);

    [Theory]
    [MemberData(nameof(RolesSinPermiso))]
    public async Task Jornada_quien_no_es_Administrador_no_la_cambia(string? rol)
    {
        var parametros = new ParametroSistema(30, 15);
        var unidad = new UnitOfWorkFalso();

        var resultado = await new ActualizarConfiguracionOperativaCommandHandler(
                new UsuarioConRolEfectivo(rol), new ParametrosFalsos(parametros), unidad)
            .Handle(JornadaNueva(), default);

        resultado.Error.Should().Be(AutoridadAjustesDelTenant.SoloAdministrador);
        parametros.HoraInicioJornada.Should().Be(new TimeOnly(8, 0));
        parametros.MedicionTiempoActiva.Should().BeFalse();
        unidad.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Jornada_el_Administrador_la_cambia()
    {
        var parametros = new ParametroSistema(30, 15);
        var unidad = new UnitOfWorkFalso();

        var resultado = await new ActualizarConfiguracionOperativaCommandHandler(
                new UsuarioConRolEfectivo("Administrador"), new ParametrosFalsos(parametros), unidad)
            .Handle(JornadaNueva(), default);

        resultado.EsExitoso.Should().BeTrue();
        parametros.HoraInicioJornada.Should().Be(new TimeOnly(7, 0));
        parametros.MedicionTiempoActiva.Should().BeTrue();
        unidad.VecesGuardado.Should().Be(1);
    }

    // ---- ActualizarPresupuestoIaCommand ----

    [Theory]
    [MemberData(nameof(RolesSinPermiso))]
    public async Task Presupuesto_de_IA_quien_no_es_Administrador_no_lo_cambia(string? rol)
    {
        var parametros = new ParametroSistema(30, 15);
        var unidad = new UnitOfWorkFalso();

        var resultado = await new ActualizarPresupuestoIaCommandHandler(
                new UsuarioConRolEfectivo(rol), new ParametrosFalsos(parametros), unidad)
            .Handle(new ActualizarPresupuestoIaCommand(250m), default);

        resultado.Error.Should().Be(AutoridadAjustesDelTenant.SoloAdministrador);
        parametros.PresupuestoMensualIaUsd.Should().BeNull();
        unidad.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Presupuesto_de_IA_el_Administrador_lo_cambia()
    {
        var parametros = new ParametroSistema(30, 15);
        var unidad = new UnitOfWorkFalso();

        var resultado = await new ActualizarPresupuestoIaCommandHandler(
                new UsuarioConRolEfectivo("Administrador"), new ParametrosFalsos(parametros), unidad)
            .Handle(new ActualizarPresupuestoIaCommand(250m), default);

        resultado.EsExitoso.Should().BeTrue();
        parametros.PresupuestoMensualIaUsd.Should().Be(250m);
        unidad.VecesGuardado.Should().Be(1);
    }

    // ---- ActualizarEstadoAutomatizacionCommand ----

    [Theory]
    [MemberData(nameof(RolesSinPermiso))]
    public async Task Automatizacion_quien_no_es_Administrador_no_la_apaga(string? rol)
    {
        var estado = new EstadoAutomatizacion(CatalogoAutomatizaciones.IngestaCorreoM365);
        var repositorio = new EstadosFalsos(estado);
        var unidad = new UnitOfWorkFalso();

        var resultado = await new ActualizarEstadoAutomatizacionCommandHandler(
                new UsuarioConRolEfectivo(rol), repositorio, unidad)
            .Handle(new ActualizarEstadoAutomatizacionCommand(CatalogoAutomatizaciones.IngestaCorreoM365, false), default);

        resultado.Error.Should().Be(AutoridadAjustesDelTenant.SoloAdministrador);
        estado.Activo.Should().BeTrue();
        repositorio.Agregados.Should().BeEmpty();
        unidad.VecesGuardado.Should().Be(0);
    }

    /// <summary>La guarda va antes que el catálogo: un trabajo desconocido no da otra respuesta a quien no puede.</summary>
    [Fact]
    public async Task Automatizacion_la_guarda_contesta_antes_que_el_catalogo()
    {
        var resultado = await new ActualizarEstadoAutomatizacionCommandHandler(
                new UsuarioConRolEfectivo("GestorCae"), new EstadosFalsos(null), new UnitOfWorkFalso())
            .Handle(new ActualizarEstadoAutomatizacionCommand("trabajo-que-no-existe", false), default);

        resultado.Error.Should().Be(AutoridadAjustesDelTenant.SoloAdministrador);
    }

    [Fact]
    public async Task Automatizacion_el_Administrador_la_apaga()
    {
        var estado = new EstadoAutomatizacion(CatalogoAutomatizaciones.IngestaCorreoM365);
        var unidad = new UnitOfWorkFalso();

        var resultado = await new ActualizarEstadoAutomatizacionCommandHandler(
                new UsuarioConRolEfectivo("Administrador"), new EstadosFalsos(estado), unidad)
            .Handle(new ActualizarEstadoAutomatizacionCommand(CatalogoAutomatizaciones.IngestaCorreoM365, false), default);

        resultado.EsExitoso.Should().BeTrue();
        estado.Activo.Should().BeFalse();
        unidad.VecesGuardado.Should().Be(1);
    }

    // ---- Dobles ----

    private sealed class UsuarioConRolEfectivo(string? rol) : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult(rol);

        public Task<string?> ObtenerRolOrigenAsync() =>
            throw new InvalidOperationException("La guarda de ajustes del Tenant no debe leer el rol de origen.");

        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }

    private sealed class ParametrosFalsos(ParametroSistema parametros) : IParametroSistemaRepository
    {
        public Task<ParametroSistema> ObtenerAsync(CancellationToken cancellationToken = default) => Task.FromResult(parametros);
        public Task<bool> SubirGeneracionPoliticaExtensionSiAcortaAsync(int? minutosInactividadSesion, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public void Agregar(ParametroSistema parametro) { }
    }

    private sealed class EstadosFalsos(EstadoAutomatizacion? existente) : IEstadoAutomatizacionRepository
    {
        public List<EstadoAutomatizacion> Agregados { get; } = [];

        public Task<EstadoAutomatizacion?> ObtenerPorTrabajoAsync(string trabajoId, CancellationToken cancellationToken = default) =>
            Task.FromResult(existente?.TrabajoId == trabajoId ? existente : null);

        public Task<IReadOnlyList<EstadoAutomatizacion>> ObtenerTodosAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<EstadoAutomatizacion>>(existente is null ? [] : [existente]);

        public void Agregar(EstadoAutomatizacion estado) => Agregados.Add(estado);
    }
}
