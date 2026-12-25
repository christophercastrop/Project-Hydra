using CaeManager.Application.Contactos;
using CaeManager.Application.Reclamaciones;
using CaeManager.Application.Reclamaciones.Queries.ObtenerLoteReclamacion;
using CaeManager.Application.Reclamaciones.Queries.ObtenerLoteReclamacionDeSeleccion;
using CaeManager.Application.Reclamaciones.Queries.ObtenerLoteReclamacionEmpresa;
using CaeManager.Application.Reclamaciones.Queries.ObtenerLoteReclamacionPorFiltro;
using CaeManager.Application.Reclamaciones.Queries.ObtenerReclamacionAEmpresaEmpleadora;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Empresas;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.Proyectos;
using CaeManager.Application.Tests.Reportes;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Contactos;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Reclamaciones;

/// <summary>
/// Reclamar las filas marcadas en un listado: las consultas de lote REALES sobre los dobles de contexto. Dos Clientes
/// empresariales con un Centro cada uno; Ana (Alfa) trabaja en los dos, Bea (Beta) en el Sur y Sara (de Subcontrata) en el
/// Norte. El Norte exige la formación y el Sur, el trabajo en altura. La misma siembra, contra PostgreSQL, en
/// <c>ReclamacionConsolidadaEmpresaEmpleadoraTests</c> (IntegrationTests).
/// </summary>
public class ObtenerLoteReclamacionDeSeleccionTests
{
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly DocumentosQueryContextFalso _documentos = new();
    private readonly TrabajadoresQueryContextFalso _trabajadores = new();
    private readonly TiposDocumentoQueryContextFalso _tipos = new();
    private readonly AsignacionesQueryContextFalso _asignaciones = new();
    private readonly CentrosQueryContextFalso _centros = new();
    private readonly ReclamacionesQueryContextFalso _reclamaciones = new();
    private readonly ContactosAgendaQueryContextFalso _contactos = new();
    private readonly ResolucionDestinatariosAgendaService _agenda;
    private readonly MediatorFalso _mediator = new();

    private readonly Empresa _clienteNorte = Empresa.CrearComoCliente("Cliente Norte", "B12345674", false, null, null);
    private readonly Empresa _clienteSur = Empresa.CrearComoCliente("Cliente Sur", "B12345674", false, null, null);
    private readonly Empresa _alfa = new("Alfa SL", "B12345674");
    private readonly Empresa _beta = new("Beta SL", "B12345674");
    private readonly Centro _norte;
    private readonly Centro _sur;
    private readonly Trabajador _ana;
    private readonly Trabajador _bea;
    private readonly Trabajador _sara = Trabajador.DeSubcontrata(Guid.NewGuid(), "Sara", "Ruiz", "12345678Z");
    private readonly TipoDocumento _certificado = new("Certificado médico", null, false, 1, AmbitoAplicacion.Trabajador);
    private readonly TipoDocumento _formacion = new("Formación", null, false, 2, AmbitoAplicacion.Trabajador);
    private readonly TipoDocumento _altura = new("Trabajo en altura", null, false, 3, AmbitoAplicacion.Trabajador);
    private readonly TipoDocumento _plan = new("Plan de prevención", null, false, 4, AmbitoAplicacion.Empresa);

    public ObtenerLoteReclamacionDeSeleccionTests()
    {
        _agenda = new ResolucionDestinatariosAgendaService(_contactos, _tipos);
        _norte = new Centro(_clienteNorte.Id, _alfa.Id, "Centro Norte");
        _sur = new Centro(_clienteSur.Id, _beta.Id, "Centro Sur");
        _ana = Trabajador.DeEmpresa(_alfa.Id, "Ana", "Pérez", "00000000T");
        _bea = Trabajador.DeEmpresa(_beta.Id, "Bea", "Ruiz", "00000001R");

        _empresas.ListaEmpresas.AddRange([_clienteNorte, _clienteSur, _alfa, _beta]);
        _centros.ListaCentros.AddRange([_norte, _sur]);
        _trabajadores.ListaTrabajadores.AddRange([_ana, _bea, _sara]);
        var alta = new DateOnly(2026, 1, 1);
        _asignaciones.ListaAsignaciones.AddRange(
            [new(_ana.Id, _norte.Id, alta), new(_ana.Id, _sur.Id, alta), new(_bea.Id, _sur.Id, alta), new(_sara.Id, _norte.Id, alta)]);
        _tipos.ListaTiposDocumento.AddRange([_certificado, _formacion, _altura, _plan]);
        _tipos.ListaTiposDocumentoCentros.AddRange(
            [new(_formacion.Id, _norte.Id, incluido: true), new(_altura.Id, _sur.Id, incluido: true)]);

        var vence = VigenciaDocumento.VenceEl(DiaDeNegocio.Hoy().AddDays(10));
        _documentos.ListaDocumentos.AddRange(_trabajadores.ListaTrabajadores.Select(t => Documento.DeTrabajador(t.Id, _certificado.Id, alta, vence)));
        _documentos.ListaDocumentos.AddRange(new[] { _alfa, _beta }.Select(e => Documento.DeEmpresa(e.Id, _plan.Id, alta, vence)));
    }

    private ReclamacionEmpresaEmpleadoraService Empleadora(AlcanceDatosServiceFalso alcance) => new(
        _trabajadores, _empresas, new DelegacionEmpresaYOficioEmpresaTests.CatalogoFalso(), alcance, PoliticaNotaInternaPruebas.Con("GestorCae"),
        _agenda, new DestinoDeReclamacionesEnviadasService(_reclamaciones, _documentos, _trabajadores, _empresas, _asignaciones, _centros),
        new ProyectosQueryContextFalso());

    private MediatorFalso Mediador(AlcanceDatosServiceFalso alcance)
    {
        var configuracion = new ConfiguracionQueryContextFalso();
        configuracion.ListaParametrosSistema.Add(new ParametroSistema(30, 7));
        var pendientes = PendientesDeReclamacionPruebas.Crear(_documentos, _tipos, _trabajadores, _asignaciones, _centros, _empresas, alcance);
        var deTrabajador = new ObtenerLoteReclamacionQueryHandler(
            configuracion, _documentos, _tipos, _trabajadores, _asignaciones, _centros, _empresas, _reclamaciones, alcance, _agenda, pendientes);
        var deEmpresa = new ObtenerLoteReclamacionEmpresaQueryHandler(
            configuracion, _documentos, _tipos, _empresas, _reclamaciones, alcance, _agenda, pendientes);
        _mediator.Despachar = peticion => peticion switch
        {
            ObtenerLoteReclamacionQuery q => deTrabajador.Handle(q, CancellationToken.None),
            ObtenerLoteReclamacionEmpresaQuery q => deEmpresa.Handle(q, CancellationToken.None),
            _ => throw new NotSupportedException(peticion.GetType().Name),
        };
        return _mediator;
    }

    private Task<IReadOnlyList<LoteReclamacionAgrupadoDto>> LotesAsync(
        OrigenSeleccionReclamacion origen, IReadOnlyList<Guid> ids, AlcanceDatosServiceFalso? alcance = null)
    {
        alcance ??= new AlcanceDatosServiceFalso();
        return new ObtenerLoteReclamacionDeSeleccionQueryHandler(Mediador(alcance), Empleadora(alcance))
            .Handle(new ObtenerLoteReclamacionDeSeleccionQuery(origen, ids), CancellationToken.None);
    }

    /// <summary>Quien solo gestiona el Sur: Beta, su Centro, su Cliente empresarial y Bea.</summary>
    private AlcanceDatosServiceFalso SoloElSur() => new(
        tieneAccesoTotal: false, clienteIdsVisibles: [_clienteSur.Id], trabajadorIdsVisibles: [_bea.Id], empresaIdsVisibles: [_beta.Id],
        centroIdsVisibles: [_sur.Id], empresaIdsParaGestion: [_beta.Id]);

    private Guid IdDe(OrigenSeleccionReclamacion origen, bool norte) => origen switch
    {
        OrigenSeleccionReclamacion.Trabajadores => norte ? _ana.Id : _bea.Id,
        OrigenSeleccionReclamacion.Empresas => norte ? _alfa.Id : _beta.Id,
        OrigenSeleccionReclamacion.Centros => norte ? _norte.Id : _sur.Id,
        _ => norte ? _clienteNorte.Id : _clienteSur.Id,
    };

    private static IEnumerable<string> Faltan(IEnumerable<LoteReclamacionAgrupadoDto> lotes, Trabajador trabajador) =>
        lotes.SelectMany(l => l.PendientesSinFecha ?? []).Where(p => p.TrabajadorId == trabajador.Id).Select(p => p.TipoDocumentoNombre);

    private static IEnumerable<Guid?> TrabajadoresDe(IEnumerable<LoteReclamacionAgrupadoDto> lotes) =>
        lotes.SelectMany(l => l.Documentos).Select(d => d.TrabajadorId).Distinct();

    [Theory]
    [InlineData(OrigenSeleccionReclamacion.Trabajadores)]
    [InlineData(OrigenSeleccionReclamacion.Empresas)]
    [InlineData(OrigenSeleccionReclamacion.Centros)]
    [InlineData(OrigenSeleccionReclamacion.ClientesEmpresariales)]
    public async Task Una_seleccion_vacia_no_da_ningun_lote(OrigenSeleccionReclamacion origen)
    {
        (await LotesAsync(origen, [])).Should().BeEmpty();
        _mediator.Enviados.Should().BeEmpty();
    }

    [Theory]
    [InlineData(OrigenSeleccionReclamacion.Trabajadores)]
    [InlineData(OrigenSeleccionReclamacion.Empresas)]
    [InlineData(OrigenSeleccionReclamacion.Centros)]
    [InlineData(OrigenSeleccionReclamacion.ClientesEmpresariales)]
    public async Task Las_consultas_de_lote_y_de_pendientes_con_una_seleccion_vacia_no_devuelven_nada(OrigenSeleccionReclamacion origen)
    {
        var alcance = new AlcanceDatosServiceFalso();
        var mediador = Mediador(alcance);
        var pendientes = PendientesDeReclamacionPruebas.Crear(_documentos, _tipos, _trabajadores, _asignaciones, _centros, _empresas, alcance);
        var vacia = new SeleccionDeReclamacion(origen, []);

        (await mediador.Send(new ObtenerLoteReclamacionQuery(IncluirPendientesSinFecha: true) { Seleccion = vacia })).Should().BeEmpty();
        (await mediador.Send(new ObtenerLoteReclamacionEmpresaQuery(IncluirPendientesSinFecha: true, EmpresaIds: []))).Should().BeEmpty();
        (await pendientes.ListarDeSeleccionParaClientesAsync(vacia, null, CancellationToken.None)).Should().BeEmpty();
        (await pendientes.ListarDeSeleccionParaEmpresasAsync([], null, CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task Un_Trabajador_de_Empresa_y_uno_de_Subcontrata_van_cada_uno_a_su_destinatario()
    {
        var lotes = await LotesAsync(OrigenSeleccionReclamacion.Trabajadores, [_ana.Id, _sara.Id]);

        lotes.Should().HaveCount(2);
        lotes[0].TitularId.Should().Be(_alfa.Id, "lo de Ana se reclama a la Empresa que la emplea");
        lotes[0].EmpresaEmpleadora.Should().NotBeNull();
        lotes[1].TitularId.Should().Be(_clienteNorte.Id, "lo de Sara, al Cliente empresarial del Centro");
        lotes[1].EmpresaEmpleadora.Should().BeNull();
        TrabajadoresDe(lotes).Should().BeEquivalentTo([(Guid?)_ana.Id, _sara.Id]);
        Faltan(lotes, _ana).Should().BeEquivalentTo("Formación", "Trabajo en altura");
    }

    [Fact]
    public async Task En_una_seleccion_mixta_el_lote_del_Cliente_empresarial_se_dirige_a_quien_recibe_lo_que_lleva()
    {
        // La altura solo la tiene Ana, que va a su Empresa; al Cliente Norte le queda lo de Sara: el certificado y la formación.
        _documentos.ListaDocumentos.Add(Documento.DeTrabajador(
            _ana.Id, _altura.Id, new DateOnly(2026, 1, 1), VigenciaDocumento.VenceEl(DiaDeNegocio.Hoy().AddDays(10))));
        var delCertificado = Contacto("Dueña del certificado", _certificado.Id, _formacion.Id);
        var deLaAltura = Contacto("Dueño de la altura", _altura.Id);

        var soloAna = await Mediador(new AlcanceDatosServiceFalso()).Send(new ObtenerLoteReclamacionQuery { Seleccion = new(OrigenSeleccionReclamacion.Trabajadores, [_ana.Id]) });
        var lotes = await LotesAsync(OrigenSeleccionReclamacion.Trabajadores, [_ana.Id, _sara.Id]);

        soloAna.Single(l => l.ClienteId == _clienteNorte.Id).Destinatarios!.Select(d => d.ContactoId).Should().Contain(deLaAltura.Id, "control: la agenda sí asigna la altura");
        var delCliente = lotes.Single(l => l.TitularId == _clienteNorte.Id);
        TrabajadoresDe([delCliente]).Should().Equal(_sara.Id);
        var destinatario = delCliente.Destinatarios.Should().ContainSingle().Subject;
        destinatario.ContactoId.Should().Be(delCertificado.Id);
        destinatario.MotivoTipos.Should().BeEquivalentTo("Certificado médico", "Formación");
    }

    private ContactoAgenda Contacto(string nombre, params Guid[] tipoDocumentoIds)
    {
        var contacto = ContactoAgenda.DeCliente(_clienteNorte.Id, nombre, "contacto@cliente.example");
        contacto.EstablecerTiposDocumento(tipoDocumentoIds);
        _contactos.ListaContactosAgenda.Add(contacto);
        _contactos.ListaContactosAgendaTiposDocumento.AddRange(contacto.TiposDocumento);
        return contacto;
    }

    [Fact]
    public async Task Los_identificadores_repetidos_cuentan_una_vez()
    {
        var lotes = await LotesAsync(OrigenSeleccionReclamacion.Trabajadores, [_ana.Id, _ana.Id]);

        lotes.Should().ContainSingle().Which.Documentos.Should().ContainSingle();
        _mediator.Enviados.OfType<ObtenerLoteReclamacionQuery>().Single().Seleccion!.Ids.Should().Equal(_ana.Id);
    }

    [Theory]
    [InlineData(OrigenSeleccionReclamacion.Centros)]
    [InlineData(OrigenSeleccionReclamacion.ClientesEmpresariales)]
    public async Task De_un_Trabajador_en_dos_Centros_con_uno_marcado_solo_falta_lo_que_exige_ese(OrigenSeleccionReclamacion origen)
    {
        var delNorte = await LotesAsync(origen, [IdDe(origen, norte: true)]);
        var deLosDos = await LotesAsync(origen, [IdDe(origen, norte: true), IdDe(origen, norte: false)]);

        TrabajadoresDe(delNorte).Should().BeEquivalentTo([(Guid?)_ana.Id, _sara.Id]);
        Faltan(delNorte, _ana).Should().Equal("Formación");
        TrabajadoresDe(deLosDos).Should().BeEquivalentTo([(Guid?)_ana.Id, _bea.Id, _sara.Id]);
        Faltan(deLosDos, _ana).Should().BeEquivalentTo("Formación", "Trabajo en altura");
        deLosDos.SelectMany(l => l.Documentos).Select(d => d.DocumentoId).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task De_cada_Empresa_marcada_sale_lo_mismo_que_en_su_ficha()
    {
        var lotes = await LotesAsync(OrigenSeleccionReclamacion.Empresas, [_beta.Id, _alfa.Id]);

        lotes.Select(l => (l.TitularId, l.Ambito)).Should().Equal(
            (_alfa.Id, AmbitoAplicacion.Empresa), (_alfa.Id, AmbitoAplicacion.Trabajador),
            (_beta.Id, AmbitoAplicacion.Empresa), (_beta.Id, AmbitoAplicacion.Trabajador));
        foreach (var empresa in new[] { _alfa, _beta })
        {
            var alcance = new AlcanceDatosServiceFalso();
            var ficha = await new ObtenerReclamacionPreventivaEmpresaQueryHandler(
                    Mediador(alcance), alcance, _empresas, _trabajadores, _asignaciones, _centros, Empleadora(alcance))
                .Handle(new ObtenerReclamacionPreventivaEmpresaQuery(empresa.Id), CancellationToken.None);
            lotes.Where(l => l.TitularId == empresa.Id).Should().BeEquivalentTo(ficha.Lotes, o => o.WithStrictOrdering());
        }
    }

    [Theory]
    [InlineData(OrigenSeleccionReclamacion.Trabajadores)]
    [InlineData(OrigenSeleccionReclamacion.Empresas)]
    [InlineData(OrigenSeleccionReclamacion.Centros)]
    [InlineData(OrigenSeleccionReclamacion.ClientesEmpresariales)]
    public async Task Lo_que_queda_fuera_de_la_Asignacion_de_Cartera_se_comporta_como_un_identificador_desconocido(OrigenSeleccionReclamacion origen)
    {
        var propio = IdDe(origen, norte: false);

        (await LotesAsync(origen, [IdDe(origen, norte: true)], SoloElSur())).Should().BeEmpty();
        (await LotesAsync(origen, [Guid.NewGuid()], SoloElSur())).Should().BeEmpty();
        var conAjeno = await LotesAsync(origen, [propio, IdDe(origen, norte: true)], SoloElSur());
        var soloPropio = await LotesAsync(origen, [propio], SoloElSur());
        soloPropio.Should().NotBeEmpty();
        conAjeno.Should().BeEquivalentTo(soloPropio, o => o.WithStrictOrdering());
    }

    // ---- Validador ----

    private static bool EsValida(OrigenSeleccionReclamacion origen, IReadOnlyList<Guid> ids) =>
        new ObtenerLoteReclamacionDeSeleccionQueryValidator().Validate(new ObtenerLoteReclamacionDeSeleccionQuery(origen, ids)).IsValid;

    [Fact]
    public void Admite_hasta_cien_identificadores()
    {
        List<Guid> cien = [.. Enumerable.Range(0, 100).Select(_ => Guid.NewGuid())];

        EsValida(OrigenSeleccionReclamacion.Trabajadores, []).Should().BeTrue();
        EsValida(OrigenSeleccionReclamacion.Trabajadores, cien).Should().BeTrue();
        EsValida(OrigenSeleccionReclamacion.Trabajadores, [.. cien, cien[0]]).Should().BeFalse("el tope cuenta los identificadores pedidos, también los repetidos");
        EsValida(OrigenSeleccionReclamacion.Trabajadores, [.. cien, Guid.NewGuid()]).Should().BeFalse();
        EsValida(OrigenSeleccionReclamacion.Trabajadores, null!).Should().BeFalse();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public void Rechaza_un_origen_no_admitido(int origen) =>
        EsValida((OrigenSeleccionReclamacion)origen, [Guid.NewGuid()]).Should().BeFalse();

    [Fact]
    public void El_lote_de_Trabajador_no_combina_una_seleccion_con_otro_filtro_de_entidad()
    {
        var validador = new ObtenerLoteReclamacionQueryValidator();
        var id = Guid.NewGuid();
        var conSeleccion = new ObtenerLoteReclamacionQuery(
            TipoDocumentoIds: [id], IncluirPendientesSinFecha: true)
        { Seleccion = new(OrigenSeleccionReclamacion.Trabajadores, [id]) };

        validador.Validate(conSeleccion).IsValid.Should().BeTrue();
        validador.Validate(conSeleccion with { CentroId = id }).IsValid.Should().BeFalse();
        validador.Validate(conSeleccion with { ClienteId = id }).IsValid.Should().BeFalse();
        validador.Validate(conSeleccion with { TrabajadorId = id }).IsValid.Should().BeFalse();
        validador.Validate(new ObtenerLoteReclamacionQuery(id, id, id, [id], true)).IsValid.Should().BeTrue("sin selección los filtros se combinan como siempre");
        validador.Validate(new ObtenerLoteReclamacionQuery()).IsValid.Should().BeTrue();
    }

    [Fact]
    public void El_lote_de_Empresa_no_combina_una_seleccion_con_una_Empresa_concreta()
    {
        var validador = new ObtenerLoteReclamacionEmpresaQueryValidator();
        var id = Guid.NewGuid();

        validador.Validate(new ObtenerLoteReclamacionEmpresaQuery(id, EmpresaIds: [id])).IsValid.Should().BeFalse();
        validador.Validate(new ObtenerLoteReclamacionEmpresaQuery(id, EmpresaIds: [])).IsValid.Should().BeFalse();
        validador.Validate(new ObtenerLoteReclamacionEmpresaQuery(EmpresaIds: [id])).IsValid.Should().BeTrue();
        validador.Validate(new ObtenerLoteReclamacionEmpresaQuery(id)).IsValid.Should().BeTrue();
        validador.Validate(new ObtenerLoteReclamacionEmpresaQuery()).IsValid.Should().BeTrue();
    }
}