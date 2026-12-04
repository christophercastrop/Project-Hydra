using CaeManager.Application.Asignaciones;
using CaeManager.Application.Asignaciones.Queries.ObtenerTrabajadoresVisitaSinAsignacion;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Trabajadores;
using CaeManager.Application.Visitas;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Visitas;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Asignaciones;

/// <summary>
/// ASVS 4.0.3 V4.2.1 / OWASP API1: la Query aplica ella misma el alcance de cartera, sin fiarse de que su llamador
/// (<c>AcordeonAsignacionesCentro</c>) le pase un Centro visible y una Visita de ese Centro. El Gestor CAE de estos
/// tests tiene una Asignación de Cartera acotada que solo alcanza <see cref="_centroDeLaCartera"/>.
/// </summary>
public class ObtenerTrabajadoresVisitaSinAsignacionQueryHandlerTests
{
    private static readonly DateOnly Inicio = new(2027, 1, 10);

    private readonly Guid _centroDeLaCartera = Guid.NewGuid();
    private readonly Guid _centroFueraDeLaCartera = Guid.NewGuid();
    private readonly Trabajador _ana = Trabajador.DeEmpresa(Guid.NewGuid(), "Ana", "Sin Asignacion", "77189989B");
    private readonly Trabajador _luis = Trabajador.DeEmpresa(Guid.NewGuid(), "Luis", "Ya Asignado", "12345678Z");
    private readonly VisitasEnMemoria _visitas = new();
    private readonly List<Asignacion> _asignaciones = [];

    [Fact]
    public async Task En_un_centro_de_la_cartera_devuelve_los_trabajadores_de_la_visita_sin_asignacion()
    {
        var visita = VisitaCon(_centroDeLaCartera, _ana, _luis);
        _asignaciones.Add(new Asignacion(_luis.Id, _centroDeLaCartera, Inicio));

        var resultado = await ConsultarAsync(visita.Id, _centroDeLaCartera);

        resultado.Select(t => t.TrabajadorId).Should().Equal(_ana.Id);
    }

    [Fact]
    public async Task En_un_centro_fuera_de_la_cartera_devuelve_vacio()
    {
        var visita = VisitaCon(_centroFueraDeLaCartera, _ana);

        var resultado = await ConsultarAsync(visita.Id, _centroFueraDeLaCartera);

        resultado.Should().BeEmpty();
    }

    /// <summary>
    /// El Centro pedido es visible, pero la Visita es de otro Centro (fuera de la cartera): sin la segunda guarda, sus
    /// Trabajadores saldrían bajo el Centro visible.
    /// </summary>
    [Fact]
    public async Task Una_visita_de_otro_centro_devuelve_vacio_aunque_el_centro_pedido_sea_visible()
    {
        // El Centro visible también tiene su Visita: la guarda tiene que mirar la pareja VisitaId/CentroId, no solo
        // que el Centro tenga alguna Visita.
        _ = VisitaCon(_centroDeLaCartera, _luis);
        var visitaAjena = VisitaCon(_centroFueraDeLaCartera, _ana);

        var resultado = await ConsultarAsync(visitaAjena.Id, _centroDeLaCartera);

        resultado.Should().BeEmpty();
    }

    /// <summary>
    /// Asistentes colgados de un VisitaId sin Visita (por ejemplo, de otro Tenant que el filtro no deja ver): sin la
    /// guarda Visita-Centro, saldrían bajo el Centro visible.
    /// </summary>
    [Fact]
    public async Task Una_visita_que_no_existe_devuelve_vacio_aunque_tenga_asistentes()
    {
        _ = VisitaCon(_centroDeLaCartera, _luis);
        var visitaInexistente = Guid.NewGuid();
        _visitas.Asistentes.Add(new VisitaTrabajador(visitaInexistente, _ana.Id));

        var resultado = await ConsultarAsync(visitaInexistente, _centroDeLaCartera);

        resultado.Should().BeEmpty();
    }

    [Fact]
    public async Task Con_la_cartera_vacia_devuelve_vacio()
    {
        var visita = VisitaCon(_centroDeLaCartera, _ana);

        var resultado = await ConsultarAsync(visita.Id, _centroDeLaCartera, centrosVisibles: []);

        resultado.Should().BeEmpty();
    }

    private Visita VisitaCon(Guid centroId, params Trabajador[] trabajadores)
    {
        var visita = new Visita(centroId, Inicio, Inicio.AddDays(1), null);
        _visitas.Lista.Add(visita);
        _visitas.Asistentes.AddRange(trabajadores.Select(t => new VisitaTrabajador(visita.Id, t.Id)));
        return visita;
    }

    private Task<IReadOnlyList<TrabajadorSinAsignacionDto>> ConsultarAsync(
        Guid visitaId, Guid centroId, IReadOnlyList<Guid>? centrosVisibles = null)
    {
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: centrosVisibles ?? [_centroDeLaCartera]);
        var handler = new ObtenerTrabajadoresVisitaSinAsignacionQueryHandler(
            _visitas, new TrabajadoresEnMemoria([_ana, _luis]), new AsignacionesEnMemoria(_asignaciones), alcance);

        return handler.Handle(new ObtenerTrabajadoresVisitaSinAsignacionQuery(visitaId, centroId), CancellationToken.None);
    }

    private sealed class VisitasEnMemoria : IVisitasQueryContext
    {
        public List<Visita> Lista { get; } = [];
        public List<VisitaTrabajador> Asistentes { get; } = [];
        public IQueryable<Visita> Visitas => new TestAsyncQueryable<Visita>(Lista.AsQueryable());
        public IQueryable<VisitaTrabajador> VisitasTrabajadores => new TestAsyncQueryable<VisitaTrabajador>(Asistentes.AsQueryable());
    }

    private sealed class TrabajadoresEnMemoria(Trabajador[] trabajadores) : ITrabajadoresQueryContext
    {
        public IQueryable<Trabajador> Trabajadores => new TestAsyncQueryable<Trabajador>(trabajadores.AsQueryable());
        public IQueryable<DeteccionTrabajador> DeteccionesTrabajador => throw new NotSupportedException();
    }

    private sealed class AsignacionesEnMemoria(List<Asignacion> asignaciones) : IAsignacionesQueryContext
    {
        public IQueryable<Asignacion> Asignaciones => new TestAsyncQueryable<Asignacion>(asignaciones.AsQueryable());
    }
}
