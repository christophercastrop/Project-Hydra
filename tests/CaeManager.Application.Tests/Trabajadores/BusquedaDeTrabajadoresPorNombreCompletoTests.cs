using CaeManager.Application.BusquedaGlobal.Queries.BuscarGlobal;
using CaeManager.Application.Common;
using CaeManager.Application.Tests.Centros;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.Proyectos;
using CaeManager.Application.Tests.Reportes;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadores;
using CaeManager.Application.Vehiculos;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Proyectos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Vehiculos;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Trabajadores;

/// <summary>
/// El buscador global (Ctrl/Cmd+K) y el listado de Trabajadores encuentran por nombre completo, en los dos órdenes y sin
/// acentos, y siguen sin enseñar a nadie de fuera de la cartera. En memoria; contra PostgreSQL, en
/// <c>BuscarGlobalAlcanceTests</c> y <c>BusquedaSinAcentosDeListadosBajoRlsTests</c>.
/// </summary>
public class BusquedaDeTrabajadoresPorNombreCompletoTests
{
    private const string DniDeMaria = "77189989B";

    private readonly CentrosQueryContextFalso _centros = new();
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly TrabajadoresQueryContextFalso _trabajadores = new();
    private readonly DocumentosQueryContextFalso _documentos = new();
    private readonly TiposDocumentoQueryContextFalso _tipos = new();
    private readonly ProyectosQueryContextFalso _proyectos = new();
    private readonly VehiculosFalsos _vehiculos = new();
    private readonly Empresa _empresa = new("Montajes Ebro S.L.");
    private readonly Trabajador _maria;
    private readonly Trabajador _guion;
    private readonly Trabajador _otraMaria;

    public BusquedaDeTrabajadoresPorNombreCompletoTests()
    {
        _empresas.ListaEmpresas.Add(_empresa);
        _maria = Trabajador.DeEmpresa(_empresa.Id, "María", "López", DniDeMaria, alias: "Mari Lo");
        _guion = Trabajador.DeEmpresa(_empresa.Id, "Ana Belén", "García-Núñez de la Torre", "10000000Z");
        _otraMaria = Trabajador.DeEmpresa(_empresa.Id, "María", "Sanz 100%", "10000001S");
        _trabajadores.ListaTrabajadores.AddRange([_maria, _guion, _otraMaria]);
    }

    public static TheoryData<string, string> TerminosDeNombreCompleto => new()
    {
        { "maria lopez", "María López" },
        { "lopez maria", "María López" },
        { "MARÍA LÓPEZ", "María López" },
        { "  maria    lopez  ", "María López" },
        { "mar lop", "María López" },
        { "lopez", "María López" },
        { "ana garcia nunez", "Ana Belén García-Núñez de la Torre" }, // el guion del apellido no estorba a quien no lo escribe
        { "garcia-nunez ana", "Ana Belén García-Núñez de la Torre" }, // ni a quien sí
        { "belen torre la de garcia ana nunez", "Ana Belén García-Núñez de la Torre" },
        { "100% maria", "María Sanz 100%" }, // «%» es texto
    };

    [Theory]
    [MemberData(nameof(TerminosDeNombreCompleto))]
    public async Task Cada_palabra_puede_estar_en_el_nombre_o_en_los_apellidos(string termino, string nombreCompleto)
    {
        var enElBuscador = (await BuscarGlobalAsync(termino)).Trabajadores;
        var enElListado = await ListarAsync(new ObtenerTrabajadoresQuery(termino));

        enElBuscador.Should().ContainSingle().Which.Titulo.Should().Be(nombreCompleto);
        enElListado.Select(t => t.Id).Should().Equal(enElBuscador.Select(t => t.Id), "las dos superficies buscan con la misma regla");
    }

    [Theory]
    [InlineData("maria garcia")] // cada palabra existe, pero en personas distintas
    [InlineData("maria lopez perez")]
    [InlineData("mari_ lopez")]
    [InlineData("% lopez")]
    [InlineData("maria-lopez")] // un guion es parte de la palabra
    public async Task Si_falta_una_palabra_no_se_encuentra(string termino)
    {
        (await BuscarGlobalAsync(termino)).Trabajadores.Should().BeEmpty();
        (await ListarAsync(new ObtenerTrabajadoresQuery(termino))).Should().BeEmpty();
    }

    [Theory]
    [InlineData("maria lopez")]
    [InlineData("lopez maria")]
    [InlineData(DniDeMaria)]
    public async Task Fuera_de_la_cartera_no_se_encuentra(string termino)
    {
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, trabajadorIdsVisibles: [_guion.Id, _otraMaria.Id]);

        (await BuscarGlobalAsync(termino, alcance)).Trabajadores.Should().BeEmpty();
        (await ListarAsync(new ObtenerTrabajadoresQuery(termino), alcance)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Sin_termino_el_listado_no_filtra_y_el_buscador_no_devuelve_nada(string? termino)
    {
        (await ListarAsync(new ObtenerTrabajadoresQuery(termino))).Should().HaveCount(3);
        (await BuscarGlobalAsync(termino ?? string.Empty)).TieneResultados.Should().BeFalse();
    }

    /// <summary>El alias y el documento del listado se siguen comparando enteros, y el documento, solo si se pide.</summary>
    [Fact]
    public async Task El_listado_conserva_el_alias_y_el_documento()
    {
        _trabajadores.ListaTrabajadores.Add(Trabajador.DeEmpresa(_empresa.Id, "Rosa", "Vidal", "10000002Q", alias: "La Jefa"));

        (await ListarAsync(new ObtenerTrabajadoresQuery("la jefa"))).Select(t => t.Nombre).Should().Equal("Rosa");
        (await ListarAsync(new ObtenerTrabajadoresQuery("7189989b"))).Select(t => t.Id).Should().Equal(_maria.Id);
        (await ListarAsync(new ObtenerTrabajadoresQuery("7189989b", BusquedaSinDni: true))).Should().BeEmpty();
        (await ListarAsync(new ObtenerTrabajadoresQuery("maria 7189989b"))).Should().BeEmpty("el documento no es una palabra del nombre");
        (await ListarAsync(new ObtenerTrabajadoresQuery("maria lopez", BusquedaSinDni: true))).Select(t => t.Id).Should().Equal(_maria.Id);
    }

    /// <summary>El buscador global no mira el alias ni fragmentos de documento, tampoco palabra a palabra.</summary>
    [Theory]
    [InlineData("la jefa")]
    [InlineData("0000002")]
    [InlineData("rosa 0000002")]
    public async Task El_buscador_global_solo_mira_el_nombre_completo(string termino)
    {
        _trabajadores.ListaTrabajadores.Add(Trabajador.DeEmpresa(_empresa.Id, "Rosa", "Vidal", "10000002Q", alias: "La Jefa"));

        (await BuscarGlobalAsync(termino)).Trabajadores.Should().BeEmpty();
        (await BuscarGlobalAsync("rosa vidal")).Trabajadores.Should().ContainSingle("control positivo");
    }

    /// <summary>Las demás categorías comparan el término entero, sin acentos, con el alcance de siempre.</summary>
    [Fact]
    public async Task Empresas_Centros_y_Documentos_se_encuentran_sin_acentos_y_dentro_de_la_cartera()
    {
        var propia = new Empresa("Instalación Cáceres Propia");
        var ajena = new Empresa("Instalación Cáceres Ajena");
        _empresas.ListaEmpresas.AddRange([propia, ajena]);
        var centro = new Centro(propia.Id, propia.Id, "Instalación Cáceres Centro");
        var centroAjeno = new Centro(ajena.Id, ajena.Id, "Instalación Cáceres Centro ajeno");
        _centros.ListaCentros.AddRange([centro, centroAjeno]);
        var tipo = new TipoDocumento("Instalación Cáceres Formación", null, false, 1, AmbitoAplicacion.Trabajador);
        _tipos.ListaTiposDocumento.Add(tipo);
        var documento = Documento.DeTrabajador(_maria.Id, tipo.Id, new DateOnly(2026, 1, 1), VigenciaDocumento.NoCaduca);
        _documentos.ListaDocumentos.AddRange(
            [documento, Documento.DeTrabajador(_otraMaria.Id, tipo.Id, new DateOnly(2026, 1, 1), VigenciaDocumento.NoCaduca)]);

        var resultado = await BuscarGlobalAsync("instalacion caceres", new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, trabajadorIdsVisibles: [_maria.Id], empresaIdsVisibles: [propia.Id],
            clienteIdsVisibles: [], subcontrataIdsVisibles: [], centroIdsVisibles: [centro.Id], vehiculoIdsVisibles: []));

        resultado.Empresas.Select(e => e.Id).Should().Equal(propia.Id);
        resultado.Centros.Select(c => c.Id).Should().Equal(centro.Id);
        resultado.Documentos.Select(d => d.Id).Should().Equal(documento.Id);
    }

    /// <summary>Las otras cuatro ramas de Documentos: el Tipo, sin acentos, con el alcance de su titular.</summary>
    [Theory]
    [InlineData(AmbitoAplicacion.Cliente)]
    [InlineData(AmbitoAplicacion.Empresa)]
    [InlineData(AmbitoAplicacion.Vehiculo)]
    [InlineData(AmbitoAplicacion.Proyecto)]
    public async Task Los_Documentos_de_cada_titular_se_encuentran_por_su_Tipo_y_dentro_de_la_cartera(AmbitoAplicacion ambito)
    {
        var propia = new Empresa("Obras Tajo S.L.");
        var ajena = new Empresa("Obras Duero S.L.");
        _empresas.ListaEmpresas.AddRange([propia, ajena]);
        var tipo = new TipoDocumento("Autorización de montaje", null, false, 1, ambito);
        _tipos.ListaTiposDocumento.Add(tipo);
        var vehiculoPropio = Vehiculo.DeEmpresa(propia.Id, "Furgoneta", "Kangoo", "4821KLM");
        var vehiculoAjeno = Vehiculo.DeEmpresa(ajena.Id, "Furgoneta", "Berlingo", "7310JHB");
        _vehiculos.Lista.AddRange([vehiculoPropio, vehiculoAjeno]);
        var proyectoPropio = Proyecto.Crear(propia.Id, Guid.NewGuid(), "Obra propia", new DateOnly(2026, 1, 1), null, null);
        var proyectoAjeno = Proyecto.Crear(ajena.Id, Guid.NewGuid(), "Obra ajena", new DateOnly(2026, 1, 1), null, null);
        _proyectos.ListaProyectos.AddRange([proyectoPropio, proyectoAjeno]);

        Documento DocumentoDe(Empresa empresa, Vehiculo vehiculo, Proyecto proyecto)
        {
            var emision = new DateOnly(2026, 1, 1);
            return ambito switch
            {
                AmbitoAplicacion.Cliente => Documento.DeCliente(empresa.Id, tipo.Id, emision, VigenciaDocumento.NoCaduca),
                AmbitoAplicacion.Empresa => Documento.DeEmpresa(empresa.Id, tipo.Id, emision, VigenciaDocumento.NoCaduca),
                AmbitoAplicacion.Vehiculo => Documento.DeVehiculo(vehiculo.Id, tipo.Id, emision, VigenciaDocumento.NoCaduca),
                _ => Documento.DeProyecto(proyecto.Id, tipo.Id, emision, VigenciaDocumento.NoCaduca)
            };
        }

        var enCartera = DocumentoDe(propia, vehiculoPropio, proyectoPropio);
        var fuera = DocumentoDe(ajena, vehiculoAjeno, proyectoAjeno);
        _documentos.ListaDocumentos.AddRange([enCartera, fuera]);

        var conCartera = await BuscarGlobalAsync("autorizacion de MONTAJE", new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, trabajadorIdsVisibles: [], empresaIdsVisibles: [propia.Id], clienteIdsVisibles: [propia.Id],
            subcontrataIdsVisibles: [], centroIdsVisibles: [], vehiculoIdsVisibles: [vehiculoPropio.Id]));
        conCartera.Documentos.Select(d => d.Id).Should().Equal(enCartera.Id);

        (await BuscarGlobalAsync("autorizacion de MONTAJE")).Documentos.Select(d => d.Id)
            .Should().BeEquivalentTo([enCartera.Id, fuera.Id], "control positivo: el término casa también con el de fuera");
    }

    private Task<ResultadoBusquedaGlobalDto> BuscarGlobalAsync(string termino, IAlcanceDatosService? alcance = null) =>
        new BuscarGlobalQueryHandler(
                _centros, _empresas, _trabajadores, _documentos, _tipos, _vehiculos, _proyectos,
                alcance ?? new AlcanceDatosServiceFalso(), new MediatorFalso(),
                CaeManager.Application.Tests.Common.PoliticaNotaInternaPruebas.Con("GestorCae"))
            .Handle(new BuscarGlobalQuery(termino), CancellationToken.None);

    private async Task<IReadOnlyList<TrabajadorListaDto>> ListarAsync(ObtenerTrabajadoresQuery consulta, IAlcanceDatosService? alcance = null)
    {
        var handler = new ObtenerTrabajadoresQueryHandler(
            _empresas, _trabajadores, _documentos, new ConfiguracionQueryContextFalso(), alcance ?? new AlcanceDatosServiceFalso(),
            new CalculoDocumentalFalso(), new AsignacionesQueryContextFalso(), _proyectos, new RequisitosObligatoriosSinIncumplidos());
        return [.. (await handler.Handle(consulta, CancellationToken.None)).Elementos];
    }

    private sealed class VehiculosFalsos : IVehiculosQueryContext
    {
        public List<Vehiculo> Lista { get; } = [];
        public IQueryable<Vehiculo> Vehiculos => new Integraciones.TestAsyncQueryable<Vehiculo>(Lista.AsQueryable());
    }
}
