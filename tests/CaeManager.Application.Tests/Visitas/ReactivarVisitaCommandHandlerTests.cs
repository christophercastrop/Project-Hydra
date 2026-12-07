using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Visitas.Antelacion;
using CaeManager.Application.Visitas.Commands.CancelarVisita;
using CaeManager.Application.Visitas.Commands.ReactivarVisita;
using CaeManager.Domain.Visitas;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.Application.Tests.Visitas;

/// <summary>
/// FS-11: reactivar una Visita cancelada exige exactamente la misma autorización
/// que cancelarla (decisión de la coordinadora, 2026-09-26): el rol lo filtra
/// <c>AutorizacionEscrituraBehavior</c> para cualquier ICommand, y el alcance de
/// GESTIÓN lo comprueba <c>AutorizacionCancelacionVisita</c> en los dos handlers.
/// </summary>
public class ReactivarVisitaCommandHandlerTests
{
    private static readonly ILogger<ReactivarVisitaCommandHandler> Log = NullLogger<ReactivarVisitaCommandHandler>.Instance;

    private sealed class EvaluadorQueAnota : IEvaluadorExpedienteVisitaService
    {
        public List<Guid> Evaluadas { get; } = [];

        public Task<bool> EvaluarAsync(Guid visitaId, CancellationToken cancellationToken = default)
        {
            Evaluadas.Add(visitaId);
            return Task.FromResult(false);
        }

        public Task EvaluarPorDocumentoAsync(Guid documentoId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private static Visita VisitaActiva() =>
        new(Guid.NewGuid(), new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 2), null);

    private static Visita VisitaCancelada()
    {
        var visita = VisitaActiva();
        visita.Cancelar(DateTime.UtcNow, "aplazada");
        return visita;
    }

    private static VisitaRepositorioFalso Repositorio(Visita visita)
    {
        var repositorio = new VisitaRepositorioFalso();
        repositorio.Agregar(visita);
        return repositorio;
    }

    [Fact]
    public async Task Reactivar_registra_el_fallo_de_evaluacion_con_el_id_de_visita()
    {
        var visita = VisitaCancelada();
        var registro = new RegistroQueCapturaTodo<ReactivarVisitaCommandHandler>();
        var handler = new ReactivarVisitaCommandHandler(
            Repositorio(visita), new UnitOfWorkFalso(), Alcance("CarteraConElCentro", visita.CentroId),
            new RegistroM9Visitas.EvaluadorQueFalla(), registro);

        var resultado = await handler.Handle(new ReactivarVisitaCommand(visita.Id, visita.Version, "Se retoma"), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        RegistroM9Visitas.Comprobar(registro,
            "No se pudo evaluar el expediente documental de la visita {VisitaId}.", "VisitaId", visita.Id, nameof(InvalidOperationException));
    }

    /// <summary>
    /// Los alcances de GESTIÓN de cada rol que puede cancelar: todo el Tenant
    /// (Administrador, Dirección CAE) o una cartera que incluye el Centro
    /// (Coordinador CAE, Gestor CAE). Se construyen sobre el Centro de la Visita.
    /// </summary>
    public static TheoryData<string> AlcancesQuePuedenCancelar => ["TodoElTenant", "CarteraConElCentro"];

    private static AlcanceDatosServiceFalso Alcance(string alcance, Guid centroId) => alcance switch
    {
        "TodoElTenant" => new AlcanceDatosServiceFalso(),
        "CarteraConElCentro" => new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: [centroId]),
        "CarteraSinElCentro" => new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: [Guid.NewGuid()]),
        "SoloLecturaDelCentro" => new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: [centroId], centroIdsParaGestion: []),
        _ => throw new ArgumentOutOfRangeException(nameof(alcance)),
    };

    /// <summary>Simetría: con cada alcance que permite cancelar, también se reactiva.</summary>
    [Theory]
    [MemberData(nameof(AlcancesQuePuedenCancelar))]
    public async Task Quien_puede_cancelar_puede_reactivar(string alcance)
    {
        var visita = VisitaActiva();
        var repositorio = Repositorio(visita);
        var alcanceDatos = Alcance(alcance, visita.CentroId);

        var cancelacion = await new CancelarVisitaCommandHandler(repositorio, new UnitOfWorkFalso(), alcanceDatos)
            .Handle(new CancelarVisitaCommand(visita.Id), CancellationToken.None);
        var unitOfWork = new UnitOfWorkFalso();
        var evaluador = new EvaluadorQueAnota();
        var reactivacion = await new ReactivarVisitaCommandHandler(repositorio, unitOfWork, alcanceDatos, evaluador, Log)
            .Handle(new ReactivarVisitaCommand(visita.Id, visita.Version, "Se retoma"), CancellationToken.None);

        cancelacion.EsExitoso.Should().BeTrue("control positivo: este alcance cancela");
        reactivacion.EsExitoso.Should().BeTrue();
        visita.EstaCancelada.Should().BeFalse();
        visita.MotivoReactivacion.Should().Be("Se retoma");
        visita.ReactivadaEnUtc.Should().NotBeNull();
        unitOfWork.VecesGuardado.Should().Be(1);
        evaluador.Evaluadas.Should().Equal([visita.Id],
            "mientras estaba cancelada el evaluador la saltaba: al reactivarla se evalúa su expediente");
    }

    /// <summary>
    /// Y el negativo, simétrico también: sin alcance de GESTIÓN sobre el Centro
    /// (Gestor CAE fuera de su cartera, o quien solo lo ve) no se cancela ni se
    /// reactiva, y se responde igual que «no existe».
    /// </summary>
    [Theory]
    [InlineData("CarteraSinElCentro")]
    [InlineData("SoloLecturaDelCentro")]
    public async Task Sin_alcance_de_gestion_no_se_cancela_ni_se_reactiva(string alcance)
    {
        var activa = VisitaActiva();
        var cancelada = VisitaCancelada();
        var cancelacion = await new CancelarVisitaCommandHandler(Repositorio(activa), new UnitOfWorkFalso(), Alcance(alcance, activa.CentroId))
            .Handle(new CancelarVisitaCommand(activa.Id), CancellationToken.None);
        var unitOfWork = new UnitOfWorkFalso();
        var reactivacion = await new ReactivarVisitaCommandHandler(Repositorio(cancelada), unitOfWork, Alcance(alcance, cancelada.CentroId), new EvaluadorQueAnota(), Log)
            .Handle(new ReactivarVisitaCommand(cancelada.Id, cancelada.Version), CancellationToken.None);

        cancelacion.Error.Codigo.Should().Be("Visita.NoEncontrada");
        reactivacion.Error.Codigo.Should().Be("Visita.NoEncontrada");
        activa.EstaCancelada.Should().BeFalse();
        cancelada.EstaCancelada.Should().BeTrue();
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    /// <summary>
    /// La mitad de rol de la simetría: los dos son ICommand, así que
    /// AutorizacionEscrituraBehavior les aplica la misma lista de roles.
    /// </summary>
    [Fact]
    public void Cancelar_y_reactivar_pasan_por_el_mismo_filtro_de_rol()
    {
        typeof(CaeManager.Application.Common.ICommandBase).IsAssignableFrom(typeof(CancelarVisitaCommand)).Should().BeTrue();
        typeof(CaeManager.Application.Common.ICommandBase).IsAssignableFrom(typeof(ReactivarVisitaCommand)).Should().BeTrue();
    }

    /// <summary>
    /// Idempotente: reactivar una Visita que ya no está cancelada (un segundo «Deshacer», otra
    /// pestaña) es éxito, sin escribir, sin tocar la reactivación ya registrada y sin reevaluar el
    /// expediente. Va antes que la versión: aunque la versión esté desfasada, el estado pedido ya es el actual.
    /// </summary>
    [Fact]
    public async Task Reactivar_una_visita_ya_reactivada_es_exito_sin_escribir()
    {
        var visita = VisitaCancelada();
        var versionAlCancelar = visita.Version;
        visita.Reactivar(new DateTime(2026, 9, 1, 8, 0, 0, DateTimeKind.Utc), "primera");
        var unitOfWork = new UnitOfWorkFalso();
        var evaluador = new EvaluadorQueAnota();

        var resultado = await new ReactivarVisitaCommandHandler(Repositorio(visita), unitOfWork, new AlcanceDatosServiceFalso(), evaluador, Log)
            .Handle(new ReactivarVisitaCommand(visita.Id, Guid.NewGuid(), "segunda"), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        visita.MotivoReactivacion.Should().Be("primera", "la reactivación ya registrada no se pisa");
        visita.ReactivadaEnUtc.Should().Be(new DateTime(2026, 9, 1, 8, 0, 0, DateTimeKind.Utc));
        unitOfWork.VecesGuardado.Should().Be(0);
        evaluador.Evaluadas.Should().BeEmpty();
        versionAlCancelar.Should().NotBe(Guid.Empty, "control: la Visita llevaba versión");
    }

    /// <summary>
    /// Versión desfasada: la Visita cambió desde que el usuario la vio (p. ej. otra persona la
    /// reactivó y la volvió a cancelar con otro motivo). Se rechaza con el código de conflicto y no se toca nada.
    /// </summary>
    [Fact]
    public async Task Con_version_desfasada_se_rechaza_con_conflicto_y_no_escribe()
    {
        var visita = VisitaCancelada();
        var unitOfWork = new UnitOfWorkFalso();
        var evaluador = new EvaluadorQueAnota();

        var resultado = await new ReactivarVisitaCommandHandler(Repositorio(visita), unitOfWork, new AlcanceDatosServiceFalso(), evaluador, Log)
            .Handle(new ReactivarVisitaCommand(visita.Id, Guid.NewGuid()), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(CaeManager.Application.Common.ConcurrenciaOptimista.CodigoConflicto);
        resultado.Error.Mensaje.Should().Contain("cambió").And.Contain("recargado");
        visita.EstaCancelada.Should().BeTrue();
        visita.ReactivadaEnUtc.Should().BeNull();
        unitOfWork.VecesGuardado.Should().Be(0);
        evaluador.Evaluadas.Should().BeEmpty();
    }

    /// <summary>
    /// La versión es obligatoria: Guid.Empty en ConcurrenciaOptimista significa «sin comprobación»,
    /// y reactivar no admite esa salida.
    /// </summary>
    [Fact]
    public void El_validador_exige_la_version()
    {
        var validador = new ReactivarVisitaCommandValidator();

        validador.Validate(new ReactivarVisitaCommand(Guid.NewGuid(), Guid.Empty)).IsValid.Should().BeFalse();
        validador.Validate(new ReactivarVisitaCommand(Guid.NewGuid(), Guid.NewGuid())).IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task El_handler_rechaza_version_vacia_aunque_no_pase_por_el_validador()
    {
        var visita = VisitaCancelada();
        var unitOfWork = new UnitOfWorkFalso();

        var resultado = await new ReactivarVisitaCommandHandler(Repositorio(visita), unitOfWork, new AlcanceDatosServiceFalso(), new EvaluadorQueAnota(), Log)
            .Handle(new ReactivarVisitaCommand(visita.Id, Guid.Empty), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Visita.VersionRequerida");
        visita.EstaCancelada.Should().BeTrue();
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    /// <summary>El alcance se comprueba antes que la versión: fuera de la cartera no se revela ni el conflicto.</summary>
    [Fact]
    public async Task Sin_alcance_se_responde_no_existe_aunque_la_version_este_desfasada()
    {
        var visita = VisitaCancelada();

        var resultado = await new ReactivarVisitaCommandHandler(Repositorio(visita), new UnitOfWorkFalso(), Alcance("CarteraSinElCentro", visita.CentroId), new EvaluadorQueAnota(), Log)
            .Handle(new ReactivarVisitaCommand(visita.Id, Guid.NewGuid()), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Visita.NoEncontrada");
    }

    [Fact]
    public async Task Falla_cuando_la_visita_no_existe()
    {
        var resultado = await new ReactivarVisitaCommandHandler(new VisitaRepositorioFalso(), new UnitOfWorkFalso(), new AlcanceDatosServiceFalso(), new EvaluadorQueAnota(), Log)
            .Handle(new ReactivarVisitaCommand(Guid.NewGuid(), Guid.NewGuid()), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Visita.NoEncontrada");
    }
}
