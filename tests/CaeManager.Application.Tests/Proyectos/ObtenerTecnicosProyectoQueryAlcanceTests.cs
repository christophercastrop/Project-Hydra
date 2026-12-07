using CaeManager.Application.Proyectos;
using CaeManager.Application.Proyectos.Queries.ObtenerTecnicosProyecto;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Domain.Proyectos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;

namespace CaeManager.Application.Tests.Proyectos;

/// <summary>
/// La consulta exige que el Proyecto sea visible por su Cliente empresarial y que cada Trabajador
/// nombrado esté dentro del ámbito efectivo del usuario.
/// </summary>
public class ObtenerTecnicosProyectoQueryAlcanceTests
{
    private static readonly Guid ClienteId = Guid.NewGuid();
    private static readonly DateOnly Inicio = new(2026, 3, 12);

    private sealed class ProyectosContextoAsincrono : IProyectosQueryContext
    {
        public List<Proyecto> ListaProyectos { get; } = [];
        public List<ProyectoTecnico> ListaProyectosTecnicos { get; } = [];

        public IQueryable<Proyecto> Proyectos => new TestAsyncQueryable<Proyecto>(ListaProyectos.AsQueryable());
        public IQueryable<ProyectoTecnico> ProyectosTecnicos => new TestAsyncQueryable<ProyectoTecnico>(ListaProyectosTecnicos.AsQueryable());
    }

    private readonly ProyectosContextoAsincrono _proyectos = new();
    private readonly TrabajadoresQueryContextFalso _trabajadores = new();
    private readonly Proyecto _proyecto;
    private readonly Trabajador _tecnico;

    public ObtenerTecnicosProyectoQueryAlcanceTests()
    {
        _proyecto = Proyecto.Crear(ClienteId, Guid.NewGuid(), "Reforma nave", Inicio, null, null);
        _proyectos.ListaProyectos.Add(_proyecto);
        _tecnico = Trabajador.DeEmpresa(Guid.NewGuid(), "Paula", "Campos Lara", "60005002A");
        _trabajadores.ListaTrabajadores.Add(_tecnico);
        _proyectos.ListaProyectosTecnicos.Add(new ProyectoTecnico(_proyecto.Id, _tecnico.Id, Inicio));
    }

    private Task<IReadOnlyList<TecnicoProyectoDto>> PedirAsync(Guid proyectoId, AlcanceDatosServiceFalso alcance) =>
        new ObtenerTecnicosProyectoQueryHandler(_proyectos, _trabajadores, alcance)
            .Handle(new ObtenerTecnicosProyectoQuery(proyectoId), CancellationToken.None);

    [Fact]
    public async Task Sin_restriccion_de_alcance_se_nombran_los_tecnicos_del_proyecto()
    {
        var tecnicos = await PedirAsync(_proyecto.Id, new AlcanceDatosServiceFalso());

        tecnicos.Should().ContainSingle().Which.Should().Match<TecnicoProyectoDto>(
            t => t.TrabajadorId == _tecnico.Id && t.TrabajadorNombreCompleto == "Paula Campos Lara" && t.EstaActivo);
    }

    [Fact]
    public async Task Con_el_Proyecto_y_el_Trabajador_visibles_se_nombra_al_tecnico()
    {
        var tecnicos = await PedirAsync(
            _proyecto.Id, new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
                clienteIdsVisibles: [ClienteId], trabajadorIdsVisibles: [_tecnico.Id]));

        tecnicos.Should().ContainSingle().Which.TrabajadorId.Should().Be(_tecnico.Id);
    }

    [Fact]
    public async Task Con_el_Cliente_empresarial_del_proyecto_fuera_del_alcance_no_se_nombra_a_nadie()
    {
        var tecnicos = await PedirAsync(
            _proyecto.Id, new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [Guid.NewGuid()]));

        tecnicos.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_Proyecto_visible_excluye_activos_y_bajas_de_Trabajadores_fuera_del_ambito()
    {
        var activoOculto = Trabajador.DeEmpresa(Guid.NewGuid(), "Iker", "Sanz", "87654321X");
        var bajaOculta = Trabajador.DeEmpresa(Guid.NewGuid(), "Leo", "Mas", "11111111H");
        _trabajadores.ListaTrabajadores.AddRange([activoOculto, bajaOculta]);
        var historicaVisible = new ProyectoTecnico(_proyecto.Id, _tecnico.Id, Inicio.AddDays(-10));
        historicaVisible.DarDeBaja(Inicio.AddDays(-5));
        var historicaOculta = new ProyectoTecnico(_proyecto.Id, bajaOculta.Id, Inicio.AddDays(-10));
        historicaOculta.DarDeBaja(Inicio.AddDays(-5));
        _proyectos.ListaProyectosTecnicos.AddRange([
            new ProyectoTecnico(_proyecto.Id, activoOculto.Id, Inicio), historicaVisible, historicaOculta]);
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            clienteIdsVisibles: [ClienteId], trabajadorIdsVisibles: [_tecnico.Id]);

        var tecnicos = await PedirAsync(_proyecto.Id, alcance);

        tecnicos.Select(t => (t.TrabajadorId, t.EstaActivo)).Should()
            .Equal((_tecnico.Id, true), (_tecnico.Id, false));
    }

    [Fact]
    public async Task Sin_ningun_Cliente_empresarial_en_el_alcance_no_se_nombra_a_nadie()
    {
        var tecnicos = await PedirAsync(
            _proyecto.Id, new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: []));

        tecnicos.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_proyecto_que_no_existe_devuelve_la_lista_vacia()
    {
        var tecnicos = await PedirAsync(Guid.NewGuid(), new AlcanceDatosServiceFalso());

        tecnicos.Should().BeEmpty();
    }
}
