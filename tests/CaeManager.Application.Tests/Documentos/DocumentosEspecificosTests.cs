using CaeManager.Application.BusquedaGlobal.Queries.BuscarGlobal;
using CaeManager.Application.DependencyInjection;
using CaeManager.Application.Documentos;
using CaeManager.Application.Documentos.Queries.ObtenerDocumentoPorId;
using CaeManager.Application.Documentos.Queries.ObtenerDocumentos;
using CaeManager.Application.Documentos.Queries.ObtenerFichaDocumento360;
using CaeManager.Application.Reclamaciones;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.Proyectos;
using CaeManager.Application.Tests.Reportes;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Application.Vehiculos;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Vehiculos;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Documentos;

/// <summary>
/// Quién ve, dentro del Tenant propietario, un Documento hecho para un Tenant TCE (CA-17): quien opera desde el lado de gestión, y nunca
/// el rol Cliente, aunque el Trabajador o la Empresa estén en su alcance.
/// </summary>
public class DocumentosEspecificosTests
{
    private static readonly DateOnly Hoy = DiaDeNegocio.Hoy();

    private readonly DocumentosQueryContextFalso _documentos = new();
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly TrabajadoresQueryContextFalso _trabajadores = new();
    private readonly ProyectosQueryContextFalso _proyectos = new();
    private readonly TiposDocumentoQueryContextFalso _tipos = new();
    private readonly CentrosQueryContextFalso _centros = new();
    private readonly ConfiguracionQueryContextFalso _configuracion = new();

    private readonly Empresa _empresa = new("Contratista Demo SL");
    private readonly Trabajador _ana;
    private readonly TipoDocumento _tipo = new("Entrega de EPI", null, false, 1, AmbitoAplicacion.Trabajador);
    private readonly DestinatarioDocumento _tce = new(Guid.NewGuid());

    private readonly Documento _general;
    private readonly Documento _deAna;
    private readonly Documento _deLaEmpresa;

    public DocumentosEspecificosTests()
    {
        _ana = Trabajador.DeEmpresa(_empresa.Id, "Ana", "Garcia", "12345678Z");
        _empresas.ListaEmpresas.Add(_empresa);
        _trabajadores.ListaTrabajadores.Add(_ana);
        _tipos.ListaTiposDocumento.Add(_tipo);
        _configuracion.ListaParametrosSistema.Add(new ParametroSistema(30, 7));
        var vigencia = VigenciaDocumento.VenceEl(Hoy.AddDays(5));
        _general = Documento.DeTrabajador(_ana.Id, _tipo.Id, Hoy.AddDays(-40), vigencia, "general.pdf");
        _deAna = Documento.DeTrabajador(_ana.Id, _tipo.Id, Hoy.AddDays(-40), vigencia, "ana.pdf", destinatario: _tce);
        _deLaEmpresa = Documento.DeEmpresa(_empresa.Id, _tipo.Id, Hoy.AddDays(-40), vigencia, "empresa.pdf", destinatario: _tce);
        _documentos.ListaDocumentos.AddRange([_general, _deAna, _deLaEmpresa]);
    }

    /// <summary>El rol Cliente con el Trabajador y la Empresa en su alcance de lectura; el Gestor CAE con el mismo.</summary>
    private AlcanceDatosServiceFalso Alcance(bool rolCliente) => new(
        tieneAccesoTotal: false, trabajadorIdsVisibles: [_ana.Id], empresaIdsVisibles: [_empresa.Id], ladoDeGestion: !rolCliente);

    private Guid[] LoQueVe(bool rolCliente) => rolCliente ? [_general.Id] : [_general.Id, _deAna.Id, _deLaEmpresa.Id];

    [Theory, InlineData(true), InlineData(false)]
    public async Task El_listado_los_ensena_a_quien_gestiona_y_dice_cuales_son(bool rolCliente)
    {
        var pagina = await new ObtenerDocumentosQueryHandler(
                _configuracion, _documentos, _empresas, _proyectos, _tipos, _trabajadores, new SinVehiculos(), Alcance(rolCliente), _centros,
                new ProveedoresPlataformaCaeQueryContextFalso())
            .Handle(new ObtenerDocumentosQuery(null, null, null, ConRecuentosPorEstado: true), default);

        pagina.Elementos.Select(d => d.Id).Should().BeEquivalentTo(LoQueVe(rolCliente));
        pagina.TotalElementos.Should().Be(LoQueVe(rolCliente).Length);
        pagina.RecuentosPorEstado!.Values.Sum().Should().Be(LoQueVe(rolCliente).Length, "un recuento también los revelaría");
        pagina.Elementos.Should().OnlyContain(d => d.EsEspecifico == (d.Id != _general.Id));
        pagina.Elementos.Should().OnlyContain(d => d.EsEspecifico == (d.DestinoEspecifico != null));
        pagina.Elementos.Single(d => d.Id == _general.Id).NombreEnPantalla.Should().Be(_tipo.Nombre);
    }

    [Fact]
    public void El_rotulo_separa_centros_homonimos_y_no_atribuye_el_nombre_a_otro_Tenant()
    {
        var centro = Guid.NewGuid();
        var otro = Guid.NewGuid();
        NombreDestinatario Contrato(Guid id) => new(_tce.TenantTceId, "Empresa Norte", id, "Planta");
        var rotulos = new RotulosDestinatarios([Contrato(centro), Contrato(otro)]);
        rotulos.Sufijo(null, null).Should().BeNull();
        rotulos.Sufijo(_tce.TenantTceId, null).Should().Contain("Empresa Norte").And.NotContain("Planta");
        var primero = rotulos.Sufijo(_tce.TenantTceId, centro);
        primero.Should().Contain("Empresa Norte").And.Contain("Planta")
            .And.NotBe(rotulos.Sufijo(_tce.TenantTceId, otro));
        rotulos.Sufijo(Guid.NewGuid(), centro).Should().NotContain("Planta").And.NotContain("Empresa Norte");
        RotulosDestinatarios.SinNombres.Sufijo(_tce.TenantTceId, centro).Should()
            .NotContain("Empresa Norte").And.NotContain("Planta").And.NotContain(centro.ToString());
    }

    [Fact]
    public async Task El_filtro_mensual_conserva_el_destinatario_y_el_aviso_al_ordenar_por_severidad()
    {
        var mensual = new TipoDocumento("Mensual", 1, true, 2, AmbitoAplicacion.Trabajador);
        _tipos.ListaTiposDocumento.Add(mensual);
        var documento = Documento.DeTrabajador(_ana.Id, mensual.Id, Hoy.AddDays(-32),
            VigenciaDocumento.VenceEl(Hoy.AddDays(-1)), "mensual.pdf", destinatario: _tce);
        _documentos.ListaDocumentos.Add(documento);
        var consulta = new ObtenerDocumentosQueryHandler(
            _configuracion, _documentos, _empresas, _proyectos, _tipos, _trabajadores, new SinVehiculos(),
            Alcance(false), _centros, new ProveedoresPlataformaCaeQueryContextFalso());
        var peticion = new ObtenerDocumentosQuery(null, null, null, EstadoDocumento.EnToleranciaMensual,
            OrdenarPor: ObtenerDocumentosQuery.OrdenPorSeveridad, ConRecuentosPorEstado: true)
        {
            ConAvisosDeEspecificos = true
        };

        var pagina = (PaginaDeDocumentos)await consulta.Handle(peticion, default);
        var fila = pagina.Elementos.Should().ContainSingle().Which;
        fila.Id.Should().Be(documento.Id);
        fila.Estado.Should().Be(EstadoDocumento.EnToleranciaMensual);
        fila.EsEspecifico.Should().BeTrue();
        fila.DestinoEspecifico.Should().Contain("#");
        pagina.AvisosEspecificos.Should().ContainSingle().Which.Id.Should().Be(documento.Id);
    }

    [Theory, InlineData(false, false, 2), InlineData(true, false, 0), InlineData(false, true, 0)]
    public async Task El_aviso_propio_solo_cuenta_especificos_visibles_hasta_el_umbral_ambar(
        bool rolCliente, bool soloGenerales, int total)
    {
        _documentos.ListaDocumentos.Add(Documento.DeTrabajador(
            _ana.Id, _tipo.Id, Hoy, VigenciaDocumento.VenceEl(Hoy.AddDays(31)), "futuro.pdf",
            destinatario: new(_tce.TenantTceId, Guid.NewGuid())));
        var consulta = new ObtenerDocumentosQueryHandler(
            _configuracion, _documentos, _empresas, _proyectos, _tipos, _trabajadores, new SinVehiculos(),
            Alcance(rolCliente), _centros, new ProveedoresPlataformaCaeQueryContextFalso());
        var peticion = new ObtenerDocumentosQuery(null, null, null, SoloGenerales: soloGenerales)
        {
            ConAvisosDeEspecificos = true
        };
        var pagina = (PaginaDeDocumentos)await consulta.Handle(peticion, default);
        pagina.TotalAvisosEspecificos.Should().Be(total);
        pagina.AvisosEspecificos.Should().HaveCount(total);
        if (total != 0)
        {
            pagina.AvisosEspecificos.Select(a => a.Id).Should().BeEquivalentTo([_deAna.Id, _deLaEmpresa.Id]);
            pagina.AvisosEspecificos.Should().OnlyContain(a => a.Fecha == Hoy.AddDays(5) && a.Documento.Contains("#"));
        }
        var sinAviso = (PaginaDeDocumentos)await consulta.Handle(peticion with { ConAvisosDeEspecificos = false }, default);
        sinAviso.AvisosEspecificos.Should().BeEmpty();
    }

    /// <summary>La API pública responde a un tercero, y su contrato no dice para quién se hizo cada uno.</summary>
    [Fact]
    public async Task Quien_pide_solo_los_generales_no_recibe_otros_ni_los_cuenta_aunque_pueda_verlos()
    {
        var alcance = Alcance(rolCliente: false);

        var pagina = await new ObtenerDocumentosQueryHandler(
                _configuracion, _documentos, _empresas, _proyectos, _tipos, _trabajadores, new SinVehiculos(), alcance, _centros,
                new ProveedoresPlataformaCaeQueryContextFalso())
            .Handle(new ObtenerDocumentosQuery(null, null, null, SoloGenerales: true), default);

        pagina.Elementos.Select(d => d.Id).Should().Equal(_general.Id);
        pagina.TotalElementos.Should().Be(1, "el total también los revelaría");
        (await PorIdAsync(_general.Id, alcance, soloGenerales: true)).Should().NotBeNull();
        (await PorIdAsync(_deAna.Id, alcance, soloGenerales: true)).Should().BeNull();
        (await PorIdAsync(_deLaEmpresa.Id, alcance, soloGenerales: true)).Should().BeNull();
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task La_busqueda_global_los_encuentra_solo_quien_gestiona(bool rolCliente)
    {
        var resultado = await new BuscarGlobalQueryHandler(
                _centros, _empresas, _trabajadores, _documentos, _tipos, new SinVehiculos(), _proyectos, Alcance(rolCliente),
                new MediatorFalso(), PoliticaNotaInternaPruebas.Con(rolCliente ? "Cliente" : "GestorCae"))
            .Handle(new BuscarGlobalQuery("entrega de epi"), default);

        resultado.Documentos.Select(d => d.Id).Should().BeEquivalentTo(LoQueVe(rolCliente));
        resultado.Documentos.Should().OnlyContain(d => d.Titulo.Contains("#") == (d.Id != _general.Id));
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task La_ficha_y_todo_lo_que_se_abre_por_su_Id_exigen_poder_verlos(bool rolCliente)
    {
        var alcance = Alcance(rolCliente);
        var todos = _documentos.ListaDocumentos.Select(d => d.Id).ToList();

        var legibles = await alcance.DocumentosLegiblesAsync(todos, _documentos, _proyectos);
        legibles.Should().BeEquivalentTo(LoQueVe(rolCliente));

        foreach (var id in todos)
        {
            (await alcance.DocumentoLegibleAsync(id, _documentos, _proyectos)).Should().Be(legibles.Contains(id));
            (await PorIdAsync(id, alcance) is not null).Should().Be(legibles.Contains(id));
        }
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task Las_citas_de_una_conversacion_pasan_por_la_misma_puerta(bool rolCliente)
    {
        var alcance = Alcance(rolCliente);

        var leidos = await ApplicationServiceCollectionExtensions
            .CrearLectorDocumentosLegibles(_documentos, _proyectos, alcance)
            .CargarAsync([], [_ana.Id], [_empresa.Id], default);

        leidos.Select(d => d.Id).Should().BeEquivalentTo(LoQueVe(rolCliente));
        leidos.Should().OnlyContain(d => (d.Destino != null) == (d.Id != _general.Id));
    }

    [Fact]
    public async Task La_ficha_no_mezcla_las_versiones_de_dos_destinatarios_ni_da_por_cumplido_un_Centro()
    {
        var delCentro = Documento.DeTrabajador(_ana.Id, _tipo.Id, Hoy.AddDays(-40), VigenciaDocumento.NoCaduca, "centro.pdf",
            destinatario: new(_tce.TenantTceId, Guid.NewGuid()));
        _documentos.ListaDocumentos.Add(delCentro);
        _centros.ListaCentros.Add(new Centro(Guid.NewGuid(), _empresa.Id, "Planta Norte"));

        foreach (var documento in new[] { _deAna, delCentro })
        {
            var detalle = await PorIdAsync(documento.Id, Alcance(rolCliente: false));
            detalle!.NombreArchivoDescarga.Should().NotContain("_v", "los otros del mismo día son de otro destinatario");
            var ficha = await FichaAsync(documento.Id, detalle);

            ficha!.Versiones.Select(v => v.Id).Should().Equal(documento.Id);
            ficha.DondeSeExige.Should().BeEmpty("lo que piden sus Centros es el general, y ni se pregunta");
        }
    }

    [Fact]
    public void Ni_se_reclaman_ni_cuentan_entre_los_que_estan_sin_confirmar()
    {
        var sinFecha = Documento.DeTrabajador(_ana.Id, _tipo.Id, Hoy, VigenciaDocumento.SinConfirmar, destinatario: _tce);
        _documentos.ListaDocumentos.Add(sinFecha);

        _documentos.Documentos.Reclamables(Hoy).Select(d => d.Id).Should().Equal(_general.Id);
        _documentos.Documentos.SinConfirmarSinFecha().Should().BeEmpty();
    }

    private Task<DocumentoDetalleDto?> PorIdAsync(Guid id, AlcanceDatosServiceFalso alcance, bool soloGenerales = false) =>
        new ObtenerDocumentoPorIdQueryHandler(_documentos, _empresas, _proyectos, _tipos, _trabajadores, new SinVehiculos(), alcance)
            .Handle(new ObtenerDocumentoPorIdQuery(id, SoloGenerales: soloGenerales), default);

    // Con un Centro a la vista y sin cálculo de lo que exige: un específico no llega a pedirlo.
    private Task<FichaDocumento360Dto?> FichaAsync(Guid id, DocumentoDetalleDto cabecera) =>
        new ObtenerFichaDocumento360QueryHandler(
                new MediatorFalso { Respuesta = cabecera }, _documentos, _tipos, _trabajadores, null!, _centros, _empresas,
                new ProveedoresPlataformaCaeQueryContextFalso(), _configuracion, null!,
                new AlcanceDatosServiceFalso(tieneAccesoTotal: true))
            .Handle(new ObtenerFichaDocumento360Query(id), default);

    private sealed class SinVehiculos : IVehiculosQueryContext
    {
        public IQueryable<Vehiculo> Vehiculos => new TestAsyncQueryable<Vehiculo>(Array.Empty<Vehiculo>().AsQueryable());
    }
}
