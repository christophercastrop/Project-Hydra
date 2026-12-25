using CaeManager.Application.Asignaciones.Commands.CrearAsignacion;
using CaeManager.Application.Asignaciones.Commands.CrearAsignaciones;
using CaeManager.Application.Asignaciones.Commands.ReactivarAsignacion;
using CaeManager.Application.Common;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Visitas.AltaDeVisita;
using CaeManager.Domain.Asignaciones;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Asignaciones;

/// <summary>
/// Qué autoridad pregunta cada camino. Crear una Asignación pregunta por la de alta, que admite la primera; reabrirla,
/// por la de la cartera. Las condiciones de la primera (rol, Subcontrata, sin Asignación activa) las decide
/// <c>AutoridadAsignacionesService</c> y se prueban en Integration con RLS.
/// </summary>
public class AutoridadDeLaPrimeraAsignacionTests
{
    private static readonly DateOnly Hoy = new(2026, 12, 26);

    private readonly MundoAcreditaciones _mundo = new();
    private readonly AsignacionRepositorioFalso _repositorio = new();
    private readonly UnitOfWorkFalso _unitOfWork = new();
    private readonly SerializacionAltasAcreditacionEmpresaFalsa _serializacion = new();
    private readonly AutoridadQueSeparaElAlta _autoridad = new();

    [Fact]
    public async Task Crear_admite_a_quien_solo_tiene_autoridad_de_alta()
    {
        var (trabajadorId, centroId) = TrabajadorYCentro();
        _autoridad.ParaAlta.Add(trabajadorId);

        var resultado = await Crear(trabajadorId, centroId);

        resultado.EsExitoso.Should().BeTrue();
        _repositorio.Asignaciones.Should().ContainSingle().Which.TrabajadorId.Should().Be(trabajadorId);
    }

    [Fact]
    public async Task Crear_vuelve_a_decidir_la_autoridad_de_alta_dentro_del_candado()
    {
        var (trabajadorId, centroId) = TrabajadorYCentro();
        _autoridad.ParaAlta.Add(trabajadorId);
        _serializacion.AlTomarElCandado = _autoridad.ParaAlta.Clear;

        var resultado = await Crear(trabajadorId, centroId);

        resultado.Error.Codigo.Should().Be("Asignacion.TrabajadorNoEncontrado");
        _repositorio.Asignaciones.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task El_lote_asigna_a_quien_tiene_autoridad_de_alta_y_omite_al_resto()
    {
        var (admitidoId, centroId) = TrabajadorYCentro();
        var ajenoId = _mundo.Trabajador("87654321X").Id;
        _autoridad.ParaAlta.Add(admitidoId);
        var handler = new CrearAsignacionesCommandHandler(
            _repositorio, _mundo.AsignacionesContexto, _autoridad, _mundo.Servicio(), _unitOfWork, _serializacion);

        var resultado = await handler.Handle(
            new CrearAsignacionesCommand([admitidoId, ajenoId], [centroId], Hoy), CancellationToken.None);

        resultado.Valor.Creadas.Should().Be(1);
        resultado.Valor.Errores.Should().ContainSingle();
        _repositorio.Asignaciones.Should().ContainSingle().Which.TrabajadorId.Should().Be(admitidoId);
    }

    [Fact]
    public async Task Con_un_centro_ajeno_la_respuesta_no_depende_de_si_el_trabajador_esta_libre()
    {
        var (libreId, centroId) = TrabajadorYCentro();
        var ocupadoId = _mundo.Trabajador("87654321X").Id;
        _autoridad.ParaAlta.Add(libreId);
        _autoridad.CentrosPropios = false;
        var lote = new CrearAsignacionesCommandHandler(
            _repositorio, _mundo.AsignacionesContexto, _autoridad, _mundo.Servicio(), _unitOfWork, _serializacion);

        (await Crear(libreId, centroId)).Error.Should().Be((await Crear(ocupadoId, centroId)).Error);
        var conLibre = await lote.Handle(new CrearAsignacionesCommand([libreId], [centroId], Hoy), CancellationToken.None);
        var conOcupado = await lote.Handle(new CrearAsignacionesCommand([ocupadoId], [centroId], Hoy), CancellationToken.None);
        conLibre.Valor.Errores.Should().Equal(conOcupado.Valor.Errores);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Deshacer_una_baja_no_pide_el_trabajador_en_cartera_pero_si_el_plazo(bool enPlazo, bool reabre)
    {
        var (trabajadorId, centroId) = TrabajadorYCentro();
        var cerrada = new Asignacion(trabajadorId, centroId, Hoy.AddDays(-30));
        cerrada.DarDeBaja(Hoy.AddDays(-10));
        _repositorio.Asignaciones.Add(cerrada);
        var handler = new ReactivarAsignacionCommandHandler(
            _repositorio, _autoridad, _mundo.Servicio(), _unitOfWork, _serializacion,
            new PlazoParaDeshacerBajaFalso(enPlazo), TimeProvider.System);

        var resultado = await handler.Handle(new ReactivarAsignacionCommand(cerrada.Id), CancellationToken.None);

        resultado.EsExitoso.Should().Be(reabre);
        if (!reabre) resultado.Error.Codigo.Should().Be("Asignacion.PlazoDeshacerCerrado");
        cerrada.EstaActiva.Should().Be(reabre);
    }

    [Fact]
    public async Task La_visita_que_asigna_usa_la_autoridad_de_alta_y_exige_a_todos()
    {
        var (admitidoId, centroId) = TrabajadorYCentro();
        _autoridad.ParaAlta.Add(admitidoId);

        (await AutoridadParaAsignar.TieneAsync(_autoridad, centroId, [admitidoId], CancellationToken.None)).Should().BeTrue();
        (await AutoridadParaAsignar.TieneAsync(_autoridad, centroId, [admitidoId, Guid.NewGuid()], CancellationToken.None))
            .Should().BeFalse();
    }

    private (Guid TrabajadorId, Guid CentroId) TrabajadorYCentro() =>
        (_mundo.Trabajador().Id, _mundo.AccesoPlataforma(_mundo.Centro("Planta de prueba")).CentroId);

    private Task<Domain.Common.Result<Guid>> Crear(Guid trabajadorId, Guid centroId) =>
        new CrearAsignacionCommandHandler(_repositorio, _autoridad, _mundo.Servicio(), _unitOfWork, _serializacion)
            .Handle(new CrearAsignacionCommand(trabajadorId, centroId, Hoy), CancellationToken.None);

    /// <summary>Los Centros son suyos según <see cref="CentrosPropios"/>; ningún Trabajador está en su cartera, solo los de <see cref="ParaAlta"/> se pueden dar de alta.</summary>
    private sealed class AutoridadQueSeparaElAlta : IAutoridadAsignacionesService
    {
        public HashSet<Guid> ParaAlta { get; } = [];
        public bool CentrosPropios { get; set; } = true;

        public Task<bool> PuedeModificarAsignacionesDelCentroAsync(Guid centroId, CancellationToken cancellationToken = default) =>
            Task.FromResult(CentrosPropios);

        public Task<IReadOnlyList<Guid>> FiltrarCentrosConAutoridadAsync(
            IReadOnlyList<Guid> centroIds, CancellationToken cancellationToken = default) =>
            Task.FromResult(CentrosPropios ? centroIds : (IReadOnlyList<Guid>)[]);

        public Task<bool> PuedeModificarAsignacionesDelTrabajadorAsync(Guid trabajadorId, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task<IReadOnlyList<Guid>> FiltrarTrabajadoresConAutoridadAsync(
            IReadOnlyList<Guid> trabajadorIds, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Guid>>([]);

        public Task<IReadOnlyList<Guid>> FiltrarTrabajadoresParaAltaAsync(
            IReadOnlyList<Guid> trabajadorIds, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Guid>>(trabajadorIds.Where(ParaAlta.Contains).ToList());
    }
}
