using System.Reflection;
using CaeManager.Application.Common;
using CaeManager.Application.Retencion;
using CaeManager.Application.Retencion.Commands;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Configuracion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Retencion;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.Application.Tests.Retencion;

/// <summary>
/// Una propuesta que ya existía, incluso autorizada, solo avanza si la política de hoy la admite
/// (<see cref="PoliticaPurgaVigente"/>). En la ejecución todo lo que lee o destruye datos va a null: si el servicio lo
/// tocara antes de comprobar la política, el test fallaría.
/// </summary>
public class PoliticaPurgaVigenteTests
{
    private static readonly DateOnly Hoy = DiaDeNegocio.Hoy();

    /// <summary>Política activa, plazo de Trabajadores, tipo de la propuesta y código del rechazo (null, avanza). La propuesta se detectó con 5 años.</summary>
    public static TheoryData<bool, int?, TipoDatoPurgable, string?> Casos() => new()
    {
        { false, 5, TipoDatoPurgable.Documentos, "Retencion.Desactivada" },
        { false, 5, TipoDatoPurgable.TrabajadoresDadosDeBaja, "Retencion.Desactivada" },
        { true, null, TipoDatoPurgable.TrabajadoresDadosDeBaja, "Retencion.TrabajadoresSinPlazo" },
        { true, 0, TipoDatoPurgable.TrabajadoresDadosDeBaja, "Retencion.TrabajadoresSinPlazo" },
        { true, -1, TipoDatoPurgable.TrabajadoresDadosDeBaja, "Retencion.TrabajadoresSinPlazo" },
        { true, 6, TipoDatoPurgable.TrabajadoresDadosDeBaja, "Retencion.PlazoAlargado" },
        { true, 5, TipoDatoPurgable.TrabajadoresDadosDeBaja, null },
        { true, 4, TipoDatoPurgable.TrabajadoresDadosDeBaja, null },
        { true, null, TipoDatoPurgable.Documentos, null },
    };

    [Theory]
    [MemberData(nameof(Casos))]
    public async Task Autorizar_exige_que_la_politica_de_hoy_admita_la_propuesta(
        bool activa, int? aniosTrabajadores, TipoDatoPurgable tipo, string? rechazo)
    {
        var solicitud = Propuesta(tipo);
        var unidad = new UnitOfWorkFalso();

        var resultado = await new ProgramarPurgaCommandHandler(Repositorio(solicitud), Politica(activa, aniosTrabajadores), new Administrador(), unidad)
            .Handle(new ProgramarPurgaCommand(solicitud.Id, Hoy), default);

        resultado.EsExitoso.Should().Be(rechazo is null);
        if (rechazo is not null) resultado.Error.Codigo.Should().Be(rechazo);
        solicitud.Estado.Should().Be(rechazo is null ? EstadoSolicitudPurga.Programada : EstadoSolicitudPurga.PendienteDeRevision);
        unidad.VecesGuardado.Should().Be(rechazo is null ? 1 : 0);
    }

    [Theory]
    [MemberData(nameof(Casos))]
    public async Task Ejecutar_lo_vuelve_a_comprobar_antes_de_leer_ningun_dato(
        bool activa, int? aniosTrabajadores, TipoDatoPurgable tipo, string? rechazo)
    {
        var solicitud = Propuesta(tipo);
        solicitud.Programar(Hoy, Guid.NewGuid(), Hoy);
        var servicio = new EjecucionPurgaService(
            null!, null!, null!, null!, null!, null!, null!, Repositorio(solicitud), null!, null!, null!, new TenantActualFijo(Guid.NewGuid()), null!,
            new TransaccionDeComandoFalsa(), null!, null!, Politica(activa, aniosTrabajadores), null!);

        var ejecutar = () => servicio.EjecutarAsync(solicitud.Id, Hoy);

        if (rechazo is null)
            (await ejecutar.Should().ThrowAsync<Exception>("control: la política la admite y sigue hasta las fuentes, que van a null"))
                .Which.Should().NotBeOfType<InvalidOperationException>();
        else
            (await ejecutar.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Be(
                PoliticaPurgaVigente.Impedimento(Politica(activa, aniosTrabajadores).Value, solicitud, Hoy)!.Mensaje);
        solicitud.Estado.Should().Be(EstadoSolicitudPurga.Programada);
    }

    [Fact]
    public async Task Con_la_politica_apagada_la_propuesta_autorizada_se_puede_descartar()
    {
        var solicitud = Propuesta(TipoDatoPurgable.TrabajadoresDadosDeBaja);
        solicitud.Programar(Hoy, Guid.NewGuid(), Hoy);

        (await new CancelarPurgaCommandHandler(Repositorio(solicitud), new Administrador(), new UnitOfWorkFalso())
            .Handle(new CancelarPurgaCommand(solicitud.Id, "Se conserva"), default)).EsExitoso.Should().BeTrue();

        solicitud.Estado.Should().Be(EstadoSolicitudPurga.Cancelada);
    }

    private static SolicitudPurga Propuesta(TipoDatoPurgable tipo) => new(tipo, 1, Hoy.AddYears(-5));

    private static IOptions<RetencionDatosOptions> Politica(bool activa, int? aniosTrabajadores) =>
        Options.Create(new RetencionDatosOptions { Activa = activa, AniosRetencionTrabajadores = aniosTrabajadores });

    private static ISolicitudPurgaRepository Repositorio(SolicitudPurga solicitud)
    {
        var repositorio = DispatchProxy.Create<ISolicitudPurgaRepository, SoloObtenerPorId>();
        ((SoloObtenerPorId)(object)repositorio).Solicitud = solicitud;
        return repositorio;
    }

    public class SoloObtenerPorId : DispatchProxy
    {
        public SolicitudPurga? Solicitud { get; set; }

        protected override object? Invoke(MethodInfo? metodo, object?[]? args) =>
            metodo!.Name == nameof(ISolicitudPurgaRepository.ObtenerPorIdAsync)
                ? Task.FromResult(Solicitud)
                : throw new NotSupportedException(metodo.Name);
    }

    private sealed class Administrador : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>("Administrador");
        public Task<string?> ObtenerRolOrigenAsync() => throw new NotSupportedException();
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }
}
