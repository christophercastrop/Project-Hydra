using CaeManager.Application.Common;
using CaeManager.Application.Retencion;
using CaeManager.Application.Retencion.Commands;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Domain.Common;
using CaeManager.Domain.Retencion;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.Application.Tests.Retencion;

/// <summary>
/// Las purgas por retención las gestiona solo el Administrador, con el rol efectivo, y la comprobación está en cada
/// handler (<see cref="AutoridadPurgaRetencion"/>). Los servicios de detección y ejecución van a null en los casos
/// denegados: si un handler los tocara antes de comprobar el rol, el test fallaría.
/// </summary>
public class AutoridadPurgaRetencionTests
{
    private static readonly DateOnly Hoy = DiaDeNegocio.Hoy();
    private static readonly IOptions<RetencionDatosOptions> PoliticaActiva =
        Options.Create(new RetencionDatosOptions { Activa = true });
    private static readonly IOptions<RetencionDatosOptions> PoliticaApagada =
        Options.Create(new RetencionDatosOptions { Activa = false });

    public static TheoryData<string?> RolesSinPermiso() =>
        new() { "GestorCae", "DireccionCae", "CoordinadorCae", "Consulta", "Cliente", null };

    [Theory]
    [MemberData(nameof(RolesSinPermiso))]
    public async Task Quien_no_es_Administrador_no_busca_diagnostica_ni_ejecuta(string? rol)
    {
        var usuario = new UsuarioConRolEfectivo(rol);

        (await new BuscarDatosPurgablesCommandHandler(null!, PoliticaActiva, usuario).Handle(new BuscarDatosPurgablesCommand(), default))
            .Error.Should().Be(AutoridadPurgaRetencion.SoloAdministrador);
        (await new DiagnosticarDatosPurgablesCommandHandler(null!, usuario).Handle(new DiagnosticarDatosPurgablesCommand(), default))
            .Error.Should().Be(AutoridadPurgaRetencion.SoloAdministrador);
        (await new EjecutarPurgaCommandHandler(null!, PoliticaActiva, usuario).Handle(new EjecutarPurgaCommand(Guid.NewGuid()), default))
            .Error.Should().Be(AutoridadPurgaRetencion.SoloAdministrador);
    }

    [Theory]
    [MemberData(nameof(RolesSinPermiso))]
    public async Task Quien_no_es_Administrador_no_cambia_la_solicitud(string? rol)
    {
        var usuario = new UsuarioConRolEfectivo(rol);
        var solicitud = new SolicitudPurga(TipoDatoPurgable.TrabajadoresDadosDeBaja, 1, Hoy.AddYears(-5));
        var repositorio = new SolicitudesFalsas(solicitud);
        var unidad = new UnitOfWorkFalso();

        Result[] resultados =
        [
            await new MarcarTenantAvisadoCommandHandler(repositorio, usuario, unidad)
                .Handle(new MarcarTenantAvisadoCommand(solicitud.Id), default),
            await new ProgramarPurgaCommandHandler(repositorio, PoliticaActiva, usuario, unidad)
                .Handle(new ProgramarPurgaCommand(solicitud.Id, Hoy), default),
            await new CancelarPurgaCommandHandler(repositorio, usuario, unidad)
                .Handle(new CancelarPurgaCommand(solicitud.Id, "Se conserva"), default),
        ];

        resultados.Should().OnlyContain(r => r.Error == AutoridadPurgaRetencion.SoloAdministrador);
        solicitud.Estado.Should().Be(EstadoSolicitudPurga.PendienteDeRevision);
        unidad.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task El_Administrador_avisa_programa_y_descarta()
    {
        var usuario = new UsuarioConRolEfectivo("Administrador");
        var solicitud = new SolicitudPurga(TipoDatoPurgable.TrabajadoresDadosDeBaja, 1, Hoy.AddYears(-5));
        var repositorio = new SolicitudesFalsas(solicitud);
        var unidad = new UnitOfWorkFalso();

        (await new MarcarTenantAvisadoCommandHandler(repositorio, usuario, unidad)
            .Handle(new MarcarTenantAvisadoCommand(solicitud.Id), default)).EsExitoso.Should().BeTrue();
        solicitud.Estado.Should().Be(EstadoSolicitudPurga.TenantAvisado);

        (await new ProgramarPurgaCommandHandler(repositorio, PoliticaActiva, usuario, unidad)
            .Handle(new ProgramarPurgaCommand(solicitud.Id, Hoy), default)).EsExitoso.Should().BeTrue();
        solicitud.Estado.Should().Be(EstadoSolicitudPurga.Programada);

        (await new CancelarPurgaCommandHandler(repositorio, usuario, unidad)
            .Handle(new CancelarPurgaCommand(solicitud.Id, "Se conserva"), default)).EsExitoso.Should().BeTrue();
        solicitud.Estado.Should().Be(EstadoSolicitudPurga.Cancelada);
        unidad.VecesGuardado.Should().Be(3);
    }

    /// <summary>El Administrador pasa la comprobación y le contesta la regla siguiente: la política apagada.</summary>
    [Fact]
    public async Task El_Administrador_con_la_politica_apagada_recibe_ese_aviso_al_buscar()
    {
        var resultado = await new BuscarDatosPurgablesCommandHandler(
                null!, Options.Create(new RetencionDatosOptions { Activa = false }), new UsuarioConRolEfectivo("Administrador"))
            .Handle(new BuscarDatosPurgablesCommand(), default);

        resultado.Error.Codigo.Should().Be("Retencion.Desactivada");
    }

    /// <summary>
    /// Una propuesta puede existir de antes, incluso ya autorizada: con la política apagada no avanza hacia la
    /// destrucción. El servicio de ejecución va a null, así que tocarlo haría fallar el test. Descartarla sí se puede.
    /// </summary>
    [Fact]
    public async Task Con_la_politica_apagada_no_se_autoriza_ni_se_ejecuta_y_si_se_descarta()
    {
        var usuario = new UsuarioConRolEfectivo("Administrador");
        var solicitud = new SolicitudPurga(TipoDatoPurgable.TrabajadoresDadosDeBaja, 1, Hoy.AddYears(-5));
        var repositorio = new SolicitudesFalsas(solicitud);
        var unidad = new UnitOfWorkFalso();

        (await new ProgramarPurgaCommandHandler(repositorio, PoliticaApagada, usuario, unidad)
            .Handle(new ProgramarPurgaCommand(solicitud.Id, Hoy), default))
            .Error.Should().Be(PoliticaRetencionDesactivada.AlAutorizarOEjecutar);
        solicitud.Estado.Should().Be(EstadoSolicitudPurga.PendienteDeRevision);
        unidad.VecesGuardado.Should().Be(0);

        solicitud.Programar(Hoy, Guid.NewGuid(), Hoy);
        (await new EjecutarPurgaCommandHandler(null!, PoliticaApagada, usuario)
            .Handle(new EjecutarPurgaCommand(solicitud.Id), default))
            .Error.Should().Be(PoliticaRetencionDesactivada.AlAutorizarOEjecutar);
        solicitud.Estado.Should().Be(EstadoSolicitudPurga.Programada);

        (await new CancelarPurgaCommandHandler(repositorio, usuario, unidad)
            .Handle(new CancelarPurgaCommand(solicitud.Id, "Se conserva"), default)).EsExitoso.Should().BeTrue();
        solicitud.Estado.Should().Be(EstadoSolicitudPurga.Cancelada);
    }

    /// <summary>Con el servicio a null, llegar a él demuestra que la comprobación deja pasar al Administrador.</summary>
    [Fact]
    public async Task El_Administrador_llega_al_servicio_al_diagnosticar_y_al_ejecutar()
    {
        var usuario = new UsuarioConRolEfectivo("Administrador");

        var diagnosticar = () => new DiagnosticarDatosPurgablesCommandHandler(null!, usuario)
            .Handle(new DiagnosticarDatosPurgablesCommand(), default);
        var ejecutar = () => new EjecutarPurgaCommandHandler(null!, PoliticaActiva, usuario)
            .Handle(new EjecutarPurgaCommand(Guid.NewGuid()), default);

        await diagnosticar.Should().ThrowAsync<NullReferenceException>();
        await ejecutar.Should().ThrowAsync<NullReferenceException>();
    }

    private sealed class UsuarioConRolEfectivo(string? rol) : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult(rol);

        public Task<string?> ObtenerRolOrigenAsync() =>
            throw new InvalidOperationException("La comprobación usa el rol efectivo, no el de origen.");

        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }

    private sealed class SolicitudesFalsas(SolicitudPurga solicitud) : ISolicitudPurgaRepository
    {
        public Task<SolicitudPurga?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(solicitud.Id == id ? solicitud : null);

        public Task<bool> ExisteAbiertaAsync(TipoDatoPurgable tipoDato, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<SolicitudPurga>> ObtenerPendientesAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<SolicitudPurga>> ObtenerEjecutablesAsync(DateOnly hoy, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public void Agregar(SolicitudPurga solicitud) => throw new NotSupportedException();
        public void AgregarDocumentosPropuestos(IEnumerable<DocumentoPropuestoPurga> propuestos) => throw new NotSupportedException();
        public void AgregarIncidencia(IncidenciaPurga incidencia) => throw new NotSupportedException();
        public Task BorrarPerfilesTrabajadorAsync(
            Guid tenantId, IReadOnlyList<Guid> trabajadorIds, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
