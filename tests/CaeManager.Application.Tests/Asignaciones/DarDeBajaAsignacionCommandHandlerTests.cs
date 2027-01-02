using System.Globalization;
using CaeManager.Application.Asignaciones.Commands.DarDeBajaAsignacion;
using CaeManager.Application.Asignaciones.Commands.DarDeBajaAsignaciones;
using CaeManager.Application.Common;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Common;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Asignaciones;

/// <summary>
/// Dos Gestores CAE sobre la misma cartera dan de baja la misma asignación: la segunda baja no
/// puede re-fechar en silencio la primera (Asignacion no lleva token de versión, así que se
/// detecta por su estado).
/// </summary>
public class DarDeBajaAsignacionCommandHandlerTests
{
    private static readonly DateOnly Alta = new(2026, 7, 2);
    private static readonly DateOnly PrimeraBaja = new(2026, 9, 25);
    private static readonly DateOnly SegundaBaja = new(2026, 10, 30);

    private readonly AsignacionRepositorioFalso _repositorio = new();
    private readonly UnitOfWorkFalso _unitOfWork = new();

    private Asignacion Nueva(bool deBaja)
    {
        var asignacion = new Asignacion(Guid.NewGuid(), Guid.NewGuid(), Alta);
        if (deBaja)
            asignacion.DarDeBaja(PrimeraBaja);
        _repositorio.Asignaciones.Add(asignacion);
        return asignacion;
    }

    [Fact]
    public async Task Da_de_baja_una_asignacion_activa()
    {
        var asignacion = Nueva(deBaja: false);

        var resultado = await new DarDeBajaAsignacionCommandHandler(_repositorio, new AutoridadTotal(), _unitOfWork)
            .Handle(new DarDeBajaAsignacionCommand(asignacion.Id, PrimeraBaja), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        asignacion.FechaBaja.Should().Be(PrimeraBaja);
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    private sealed class RelojDeBaja : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
    }

    [Fact]
    public async Task Rechaza_la_baja_de_manana_sin_cerrar_la_asignacion_y_admite_la_de_hoy()
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojDeBaja());
        var hoy = DiaDeNegocio.Hoy();
        var asignacion = new Asignacion(Guid.NewGuid(), Guid.NewGuid(), hoy);
        _repositorio.Asignaciones.Add(asignacion);
        var handler = new DarDeBajaAsignacionCommandHandler(_repositorio, new AutoridadTotal(), _unitOfWork);

        var futura = await handler.Handle(new DarDeBajaAsignacionCommand(asignacion.Id, hoy.AddDays(1)), CancellationToken.None);

        futura.Error.Codigo.Should().Be("Asignacion.FechaBajaInvalida");
        asignacion.FechaBaja.Should().BeNull();
        _unitOfWork.VecesGuardado.Should().Be(0);

        var inmediata = await handler.Handle(new DarDeBajaAsignacionCommand(asignacion.Id, hoy), CancellationToken.None);
        inmediata.EsExitoso.Should().BeTrue();
        asignacion.FechaBaja.Should().Be(hoy);
    }

    [Fact]
    public async Task Un_alta_futura_solo_se_puede_cancelar_en_su_fecha()
    {
        var alta = DiaDeNegocio.Hoy().AddDays(7);
        var asignacion = new Asignacion(Guid.NewGuid(), Guid.NewGuid(), alta);
        _repositorio.Asignaciones.Add(asignacion);
        var handler = new DarDeBajaAsignacionCommandHandler(_repositorio, new AutoridadTotal(), _unitOfWork);

        var posterior = await handler.Handle(new DarDeBajaAsignacionCommand(asignacion.Id, alta.AddDays(1)), CancellationToken.None);
        posterior.EsFallido.Should().BeTrue();
        asignacion.FechaBaja.Should().BeNull();

        var cancelada = await handler.Handle(new DarDeBajaAsignacionCommand(asignacion.Id, alta), CancellationToken.None);
        cancelada.EsExitoso.Should().BeTrue();
        asignacion.FechaBaja.Should().Be(alta);
    }

    [Fact]
    public async Task El_lote_solo_cancela_el_alta_futura_que_coincide_con_la_fecha_y_admite_hoy_para_el_resto()
    {
        var hoy = DiaDeNegocio.Hoy();
        var alta = hoy.AddDays(7);
        var actual = new Asignacion(Guid.NewGuid(), Guid.NewGuid(), hoy);
        var futura = new Asignacion(Guid.NewGuid(), actual.CentroId, alta);
        _repositorio.Asignaciones.Add(actual);
        _repositorio.Asignaciones.Add(futura);
        var handler = new DarDeBajaAsignacionesCommandHandler(_repositorio, new AutoridadTotal(), _unitOfWork);

        var lote = await handler.Handle(new DarDeBajaAsignacionesCommand([actual.Id, futura.Id], alta), CancellationToken.None);

        lote.Valor.DadasDeBaja.Should().Be(1);
        lote.Valor.Errores.Should().ContainSingle().Which.Should().Contain("inmediata");
        actual.FechaBaja.Should().BeNull();
        futura.FechaBaja.Should().Be(alta);

        var inmediata = await handler.Handle(new DarDeBajaAsignacionesCommand([actual.Id], hoy), CancellationToken.None);
        inmediata.Valor.DadasDeBaja.Should().Be(1);
        actual.FechaBaja.Should().Be(hoy);
    }

    [Fact]
    public async Task No_re_fecha_una_baja_ya_dada_por_otra_persona()
    {
        var asignacion = Nueva(deBaja: true);

        var resultado = await new DarDeBajaAsignacionCommandHandler(_repositorio, new AutoridadTotal(), _unitOfWork)
            .Handle(new DarDeBajaAsignacionCommand(asignacion.Id, SegundaBaja), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Asignacion.YaDeBaja");
        asignacion.FechaBaja.Should().Be(PrimeraBaja);
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task El_lote_da_de_baja_las_activas_y_senala_la_que_otra_persona_ya_cerro()
    {
        var activa = Nueva(deBaja: false);
        var yaCerrada = Nueva(deBaja: true);

        var resultado = await new DarDeBajaAsignacionesCommandHandler(_repositorio, new AutoridadTotal(), _unitOfWork)
            .Handle(new DarDeBajaAsignacionesCommand([activa.Id, yaCerrada.Id], SegundaBaja), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.DadasDeBaja.Should().Be(1);
        resultado.Valor.Errores.Should().ContainSingle().Which.Should().Contain("ya estaba dada de baja");
        activa.FechaBaja.Should().Be(SegundaBaja);
        yaCerrada.FechaBaja.Should().Be(PrimeraBaja, "la baja de la otra persona no se pisa");
    }

    [Fact]
    public async Task El_lote_en_catalan_explica_las_bajas_fallidas_sin_revelar_si_existe_una_asignacion_ajena()
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojDeBaja());
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ca-ES");
            var activa = Nueva(deBaja: false);
            var ajena = Nueva(deBaja: false);
            var cerrada = Nueva(deBaja: true);
            var autoridad = new AutoridadTotal { CentroExcluido = ajena.CentroId };
            var handler = new DarDeBajaAsignacionesCommandHandler(_repositorio, autoridad, _unitOfWork);

            var lote = await handler.Handle(new DarDeBajaAsignacionesCommand(
                [Guid.NewGuid(), ajena.Id, cerrada.Id, activa.Id], DiaDeNegocio.Hoy().AddDays(1)), CancellationToken.None);

            lote.Valor.DadasDeBaja.Should().Be(0);
            lote.Valor.Errores.Should().Equal(
                "Una assignació ja no existia.",
                "Una assignació ja no existia.",
                "Una assignació ja estava donada de baixa.",
                "La baixa és immediata. Si l’alta és futura, només es pot cancel·lar amb la mateixa data de l’alta.");
            var previa = await handler.Handle(new DarDeBajaAsignacionesCommand([activa.Id], Alta.AddDays(-1)), CancellationToken.None);
            previa.Valor.Errores.Should().ContainSingle().Which.Should().Be("La data de baixa no pot ser anterior a la data d’alta.");
            activa.FechaBaja.Should().BeNull();
            ajena.FechaBaja.Should().BeNull();
            cerrada.FechaBaja.Should().Be(PrimeraBaja);
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }

    private sealed class AutoridadTotal : IAutoridadAsignacionesService
    {
        public Guid? CentroExcluido { get; init; }

        public Task<bool> PuedeModificarAsignacionesDelCentroAsync(Guid centroId, CancellationToken cancellationToken = default) =>
            Task.FromResult(centroId != CentroExcluido);

        public Task<IReadOnlyList<Guid>> FiltrarCentrosConAutoridadAsync(
            IReadOnlyList<Guid> centroIds, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Guid>>(centroIds.Where(id => id != CentroExcluido).ToList());

        public Task<IReadOnlyList<Guid>> FiltrarTrabajadoresConAutoridadAsync(
            IReadOnlyList<Guid> trabajadorIds, CancellationToken cancellationToken = default) =>
            Task.FromResult(trabajadorIds);
    }
}
