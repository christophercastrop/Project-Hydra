using CaeManager.Application.Asignaciones.Commands.ReactivarAsignacion;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Acreditacion;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Domain.Asignaciones;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Asignaciones;

/// <summary>
/// FS-13: «Deshacer» de la baja de una asignación. Reabrir es volver a dar de
/// alta, así que exige la autoridad del alta (trabajador y centro) y respeta
/// DEC-19 sin tropezar con su propia fila.
/// </summary>
public class ReactivarAsignacionCommandHandlerTests
{
    private static readonly DateOnly Alta = new(2026, 7, 2);
    private static readonly DateOnly Baja = new(2026, 9, 25);

    private readonly Guid _trabajadorId = Guid.NewGuid();
    private readonly Guid _centroId = Guid.NewGuid();
    private readonly AsignacionRepositorioFalso _repositorio = new();
    private readonly UnitOfWorkFalso _unitOfWork = new();
    private readonly AltaAcreditacionesFalsa _altaAcreditaciones = new();
    private bool _enPlazo = true;

    private Asignacion Cerrada(DateOnly alta, DateOnly baja)
    {
        var asignacion = new Asignacion(_trabajadorId, _centroId, alta);
        asignacion.DarDeBaja(baja);
        _repositorio.Asignaciones.Add(asignacion);
        return asignacion;
    }

    private Task<Domain.Common.Result> Reactivar(Guid id, AutoridadFalsa? autoridad = null) =>
        new ReactivarAsignacionCommandHandler(_repositorio, autoridad ?? new AutoridadFalsa(), _altaAcreditaciones, _unitOfWork, new CaeManager.Application.Tests.Documentos.SerializacionAltasAcreditacionEmpresaFalsa(),
                new PlazoParaDeshacerBajaFalso(_enPlazo), TimeProvider.System)
            .Handle(new ReactivarAsignacionCommand(id), CancellationToken.None);

    [Fact]
    public async Task Reabre_la_asignacion_cerrada_sin_tropezar_con_su_propia_fila()
    {
        var asignacion = Cerrada(Alta, Baja);

        var resultado = await Reactivar(asignacion.Id);

        resultado.EsExitoso.Should().BeTrue(
            "su propio rango cerrado cae dentro del que se comprueba y no puede contar como solape");
        asignacion.FechaBaja.Should().BeNull();
        asignacion.FechaAlta.Should().Be(Alta, "deshacer conserva la fecha de alta de siempre");
        _unitOfWork.VecesGuardado.Should().Be(1);
        _altaAcreditaciones.Asignaciones.Should().Equal([asignacion],
            "reabierta vuelve a estar de alta en la plataforma del Centro, como tras un alta");
    }

    [Fact]
    public async Task Sin_autoridad_sobre_el_centro_no_la_reabre_y_no_confirma_que_exista()
    {
        var asignacion = Cerrada(Alta, Baja);

        var resultado = await Reactivar(asignacion.Id, new AutoridadFalsa { SobreCentro = false });

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Asignacion.NoEncontrada");
        asignacion.FechaBaja.Should().Be(Baja);
        _unitOfWork.VecesGuardado.Should().Be(0);
        _altaAcreditaciones.Asignaciones.Should().BeEmpty();
    }

    [Fact]
    public async Task Fuera_de_plazo_o_si_la_baja_es_de_otra_persona_no_la_reabre()
    {
        var asignacion = Cerrada(Alta, Baja);
        _enPlazo = false;

        var resultado = await Reactivar(asignacion.Id);

        resultado.EsFallido.Should().BeTrue(
            "sin el plazo, una asignación vieja devolvería a la cartera a un trabajador que ya no está en ella");
        resultado.Error.Codigo.Should().Be("Asignacion.PlazoDeshacerCerrado");
        asignacion.FechaBaja.Should().Be(Baja);
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task El_plazo_se_mide_desde_que_se_pide_y_no_desde_que_se_toma_el_candado()
    {
        var asignacion = Cerrada(Alta, Baja);
        var pedido = new DateTimeOffset(2026, 9, 25, 10, 0, 0, TimeSpan.Zero);
        var reloj = new RelojQueAvanza { Ahora = pedido };
        var plazo = new PlazoParaDeshacerBajaFalso();
        var serializacion = new CaeManager.Application.Tests.Documentos.SerializacionAltasAcreditacionEmpresaFalsa
        {
            AlTomarElCandado = () => reloj.Ahora = pedido.AddSeconds(30)
        };

        await new ReactivarAsignacionCommandHandler(
                _repositorio, new AutoridadFalsa(), _altaAcreditaciones, _unitOfWork, serializacion, plazo, reloj)
            .Handle(new ReactivarAsignacionCommand(asignacion.Id), CancellationToken.None);

        plazo.PedidoUtc.Should().Be(pedido.UtcDateTime);
    }

    private sealed class RelojQueAvanza : TimeProvider
    {
        public DateTimeOffset Ahora { get; set; }

        public override DateTimeOffset GetUtcNow() => Ahora;
    }

    [Fact]
    public async Task Una_asignacion_ya_activa_no_se_reabre()
    {
        var asignacion = new Asignacion(_trabajadorId, _centroId, Alta);
        _repositorio.Asignaciones.Add(asignacion);

        var resultado = await Reactivar(asignacion.Id);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Asignacion.YaActiva");
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Si_ya_hay_otra_alta_activa_en_el_mismo_centro_no_se_reabre()
    {
        var asignacion = Cerrada(Alta, Baja);
        _repositorio.Asignaciones.Add(new Asignacion(_trabajadorId, _centroId, Baja.AddDays(1)));

        var resultado = await Reactivar(asignacion.Id);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Asignacion.YaActiva");
        asignacion.FechaBaja.Should().Be(Baja);
    }

    [Fact]
    public async Task Si_otra_asignacion_cerrada_posterior_pisa_el_rango_reabierto_no_se_reabre()
    {
        var asignacion = Cerrada(Alta, Baja);
        Cerrada(Baja.AddDays(10), Baja.AddDays(20));

        var resultado = await Reactivar(asignacion.Id);

        resultado.EsFallido.Should().BeTrue("reabierta ocuparía [alta, ∞) y pisaría la posterior (DEC-19)");
        resultado.Error.Codigo.Should().Be("Asignacion.SolapaConOtra");
        asignacion.FechaBaja.Should().Be(Baja);
    }

    [Fact]
    public async Task Una_asignacion_que_no_existe_da_no_encontrada()
    {
        var resultado = await Reactivar(Guid.NewGuid());

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Asignacion.NoEncontrada");
    }

    private sealed class AltaAcreditacionesFalsa : IAltaAcreditacionesPlataformaService
    {
        public List<Asignacion> Asignaciones { get; } = [];

        public Task<int> AgregarPendientesAsync(AltasConAcreditacion altas, CancellationToken cancellationToken = default)
        {
            Asignaciones.AddRange(altas.Asignaciones);
            return Task.FromResult(0);
        }
    }

    private sealed class AutoridadFalsa : IAutoridadAsignacionesService
    {
        public bool SobreCentro { get; init; } = true;

        public Task<bool> PuedeModificarAsignacionesDelCentroAsync(Guid centroId, CancellationToken cancellationToken = default) =>
            Task.FromResult(SobreCentro);

        public Task<IReadOnlyList<Guid>> FiltrarCentrosConAutoridadAsync(
            IReadOnlyList<Guid> centroIds, CancellationToken cancellationToken = default) =>
            Task.FromResult(SobreCentro ? centroIds : (IReadOnlyList<Guid>)[]);

        public Task<IReadOnlyList<Guid>> FiltrarTrabajadoresConAutoridadAsync(
            IReadOnlyList<Guid> trabajadorIds, CancellationToken cancellationToken = default) =>
            Task.FromResult(trabajadorIds);
    }
}
