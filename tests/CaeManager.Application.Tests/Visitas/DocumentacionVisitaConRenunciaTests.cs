using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.Reportes;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Application.Visitas;
using CaeManager.Application.Visitas.Queries.ObtenerDocumentacionVisita;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Visitas;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Visitas;

/// <summary>
/// El detalle de la Visita trata la renuncia como el resto de lectores (evaluación de acceso del Centro, plan de la Visita):
/// un Documento en renuncia (<see cref="Documento.EsRenuncia"/>, decisión del 2026-10-17) no cubre el requisito, así que
/// el Tipo exigido sale «Faltante», en coherencia con la Gestión que esa renuncia dispara. Contextos falsos, sin Postgres.
/// </summary>
public class DocumentacionVisitaConRenunciaTests
{
    private static readonly DateOnly Hoy = DiaDeNegocio.Hoy();

    private readonly CentrosQueryContextFalso _centros = new();
    private readonly DocumentosQueryContextFalso _documentos = new();
    private readonly TiposDocumentoQueryContextFalso _tipos = new();
    private readonly TrabajadoresQueryContextFalso _trabajadores = new();
    private readonly ConfiguracionQueryContextFalso _configuracion = new();
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly VisitasQueryContextFalso _visitas = new();

    private readonly Empresa _titular = Empresa.CrearComoCliente("Titular Demo SA", "B12345674", esCritico: false, notas: null, ejecutivoUsuarioId: null);
    private readonly Empresa _proveedora = new("Contratista Demo SL", "B12345674");
    private readonly Centro _centro;
    private readonly Trabajador _trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Ana", "Garcia", "12345678Z");
    private readonly TipoDocumento _tipo;
    private readonly Visita _visita;

    public DocumentacionVisitaConRenunciaTests()
    {
        _centro = new Centro(_titular.Id, _proveedora.Id, "Nave Norte");
        _centros.ListaCentros.Add(_centro);
        _empresas.ListaEmpresas.AddRange([_titular, _proveedora]);
        _trabajadores.ListaTrabajadores.Add(_trabajador);
        _configuracion.ListaParametrosSistema.Add(new ParametroSistema(umbralAmbarDias: 30, umbralRojoDias: 7));

        _tipo = new TipoDocumento(
            "Aptitud médica", vigenciaMeses: null, aplicaVencimientoAutomatico: false, orden: 1,
            AmbitoAplicacion.Trabajador, RequisitoDocumental.Si);
        _tipo.EstablecerDatosAdicionales(DatosAdicionalesDocumento.Renuncia);
        _tipos.ListaTiposDocumento.Add(_tipo);

        _visita = new Visita(_centro.Id, Hoy.AddDays(3), Hoy.AddDays(3), null);
        _visita.RegistrarOrigenSolicitud(Guid.NewGuid(), DateTime.UtcNow.AddHours(-1));
        _visitas.ListaVisitas.Add(_visita);
        _visitas.ListaVisitasTrabajadores.Add(new VisitaTrabajador(_visita.Id, _trabajador.Id));
    }

    private Documento Documento(bool esRenuncia)
    {
        var documento = Domain.Documentos.Documento.DeTrabajador(_trabajador.Id, _tipo.Id, Hoy, VigenciaDocumento.NoCaduca);
        if (esRenuncia)
            documento.EstablecerDatosAdicionales(_tipo, horas: null, nivel: null, esRenuncia: true);
        _documentos.ListaDocumentos.Add(documento);
        return documento;
    }

    private async Task<IReadOnlyList<DocumentoVisitaItemDto>> DocumentosDelTrabajador() =>
        (await Documentacion()).Trabajadores.Single().Documentacion.Documentos;

    private async Task<DocumentacionVisitaDto> Documentacion() =>
        (await new ObtenerDocumentacionVisitaQueryHandler(
                _visitas, _centros, _documentos, _tipos, _trabajadores, _empresas, _configuracion, new AlcanceDatosServiceFalso())
            .Handle(new ObtenerDocumentacionVisitaQuery(_visita.Id), CancellationToken.None))!;

    /// <summary>
    /// La Visita acaba dentro de tres días. La cobertura usa el vencimiento para este Centro (periodicidad especial) y el último
    /// día de la Visita; <c>Estado</c> sigue siendo el general del Documento a día de hoy, que es lo que leen las demás pantallas.
    /// </summary>
    [Theory]
    [InlineData(-30, 300, null, EstadoDocumento.Vigente, CoberturaDeVisita.Cubierto)]
    [InlineData(-30, 3, null, EstadoDocumento.Urgente, CoberturaDeVisita.Cubierto)]
    [InlineData(-30, 2, null, EstadoDocumento.Urgente, CoberturaDeVisita.VenceAntes)]
    [InlineData(-240, 125, 6, EstadoDocumento.Vigente, CoberturaDeVisita.VenceAntes)]
    [InlineData(-240, -5, 12, EstadoDocumento.Vencido, CoberturaDeVisita.VenceAntes)]
    [InlineData(-240, 2, 24, EstadoDocumento.Urgente, CoberturaDeVisita.VenceAntes)]
    [InlineData(-240, 125, 24, EstadoDocumento.Vigente, CoberturaDeVisita.Cubierto)]
    public async Task La_cobertura_usa_la_periodicidad_del_Centro_y_el_fin_de_la_Visita(
        int emitido, int vence, int? periodicidadMeses, EstadoDocumento estado, CoberturaDeVisita cobertura)
    {
        _tipos.ListaTiposDocumentoCentros.Add(new TipoDocumentoCentro(_tipo.Id, _centro.Id, incluido: true, periodicidadEspecialMeses: periodicidadMeses));
        _documentos.ListaDocumentos.Add(Domain.Documentos.Documento.DeTrabajador(
            _trabajador.Id, _tipo.Id, Hoy.AddDays(emitido), VigenciaDocumento.VenceEl(Hoy.AddDays(vence))));

        var item = (await DocumentosDelTrabajador()).Should().ContainSingle().Subject;

        item.Estado.Should().Be(estado);
        item.Cobertura.Should().Be(cobertura);
        // La fecha que justifica renovar es la de este Centro: la del Documento, salvo que su periodicidad la adelante (6 meses).
        DateOnly? vencimientoEnElCentro = cobertura != CoberturaDeVisita.VenceAntes ? null
            : periodicidadMeses == 6 ? Hoy.AddDays(emitido).AddMonths(6) : Hoy.AddDays(vence);
        item.VencimientoEnElCentro.Should().Be(vencimientoEnElCentro);
    }

    [Fact]
    public async Task Con_varios_documentos_que_vencen_antes_manda_el_que_mas_dura()
    {
        foreach (var vence in new[] { 1, 2 })
            _documentos.ListaDocumentos.Add(Domain.Documentos.Documento.DeTrabajador(
                _trabajador.Id, _tipo.Id, Hoy.AddDays(-30), VigenciaDocumento.VenceEl(Hoy.AddDays(vence))));

        var items = await DocumentosDelTrabajador();

        items.Should().HaveCount(2).And.OnlyContain(i =>
            i.Cobertura == CoberturaDeVisita.VenceAntes && i.VencimientoEnElCentro == Hoy.AddDays(2));
    }

    [Fact]
    public async Task Sin_fecha_confirmada_la_cobertura_no_se_sabe_salvo_que_otro_documento_cubra()
    {
        _documentos.ListaDocumentos.Add(Domain.Documentos.Documento.DeTrabajador(_trabajador.Id, _tipo.Id, Hoy, VigenciaDocumento.SinConfirmar));
        (await DocumentosDelTrabajador()).Should().ContainSingle().Which.Cobertura.Should().Be(CoberturaDeVisita.SinConfirmar);

        Documento(esRenuncia: false);
        (await DocumentosDelTrabajador()).Should().ContainSingle().Which.Cobertura.Should().Be(CoberturaDeVisita.Cubierto);
    }

    [Fact]
    public async Task Un_requisito_sin_documento_o_con_solo_una_renuncia_no_esta_cubierto()
    {
        (await DocumentosDelTrabajador()).Should().ContainSingle().Which.Cobertura.Should().Be(CoberturaDeVisita.Falta);

        Documento(esRenuncia: true);
        (await DocumentosDelTrabajador()).Should().ContainSingle().Which.Cobertura.Should().Be(CoberturaDeVisita.Falta);
    }

    [Fact]
    public async Task Un_Tipo_que_el_Centro_no_exige_o_archivado_no_cuenta_como_algo_que_falte()
    {
        var opcional = new TipoDocumento("Carné de carretillas", vigenciaMeses: null, aplicaVencimientoAutomatico: false, orden: 2,
            AmbitoAplicacion.Trabajador, RequisitoDocumental.No);
        _tipos.ListaTiposDocumento.Add(opcional);
        _documentos.ListaDocumentos.Add(Domain.Documentos.Documento.DeTrabajador(
            _trabajador.Id, opcional.Id, Hoy.AddDays(-30), VigenciaDocumento.VenceEl(Hoy.AddDays(1))));
        _tipo.Archivar(null);
        _tipos.ListaTiposDocumentoCentros.Add(new TipoDocumentoCentro(_tipo.Id, _centro.Id, incluido: true));

        var documentos = await DocumentosDelTrabajador();

        documentos.Should().ContainSingle(d => d.TipoDocumentoId == opcional.Id).Which.Cobertura.Should().Be(CoberturaDeVisita.Cubierto);
        var archivado = documentos.Should().ContainSingle(d => d.TipoDocumentoId == _tipo.Id).Subject;
        archivado.Estado.Should().Be(EstadoDocumento.Faltante, "control: el Centro lo sigue incluyendo y el estado general no cambia");
        archivado.Cobertura.Should().Be(CoberturaDeVisita.Cubierto);
    }

    [Fact]
    public async Task Un_Trabajador_vinculado_que_ya_no_se_lee_se_cuenta_aparte()
    {
        (await Documentacion()).TrabajadoresNoEncontrados.Should().Be(0);

        _visitas.ListaVisitasTrabajadores.Add(new VisitaTrabajador(_visita.Id, Guid.NewGuid()));

        var documentacion = await Documentacion();
        documentacion.Trabajadores.Should().ContainSingle();
        documentacion.TrabajadoresNoEncontrados.Should().Be(1);
    }

    [Fact]
    public async Task Un_requisito_cuyo_unico_documento_es_una_renuncia_sale_Faltante()
    {
        var renuncia = Documento(esRenuncia: true);

        var item = (await DocumentosDelTrabajador()).Should().ContainSingle(d => d.TipoDocumentoId == _tipo.Id).Subject;
        item.Estado.Should().Be(EstadoDocumento.Faltante);
        item.DocumentoId.Should().Be(renuncia.Id, "el Gestor CAE sigue viendo el Documento en renuncia");
    }

    [Fact]
    public async Task Una_renuncia_en_un_Tipo_no_exigido_no_se_marca_Faltante()
    {
        var noExigido = new TipoDocumento(
            "Otro apto", vigenciaMeses: null, aplicaVencimientoAutomatico: false, orden: 2,
            AmbitoAplicacion.Trabajador, RequisitoDocumental.No);
        noExigido.EstablecerDatosAdicionales(DatosAdicionalesDocumento.Renuncia);
        _tipos.ListaTiposDocumento.Add(noExigido);
        var renuncia = Domain.Documentos.Documento.DeTrabajador(_trabajador.Id, noExigido.Id, Hoy, VigenciaDocumento.NoCaduca);
        renuncia.EstablecerDatosAdicionales(noExigido, horas: null, nivel: null, esRenuncia: true);
        _documentos.ListaDocumentos.Add(renuncia);

        (await DocumentosDelTrabajador()).Should().NotContain(d => d.Estado == EstadoDocumento.Faltante && d.TipoDocumentoId == noExigido.Id);
    }

    [Fact]
    public async Task La_copia_vencida_con_archivo_no_oculta_que_falta_el_archivo_de_la_vigente_hoy()
    {
        _documentos.ListaDocumentos.Add(Domain.Documentos.Documento.DeTrabajador(
            _trabajador.Id, _tipo.Id, Hoy.AddDays(-30), VigenciaDocumento.VenceEl(Hoy.AddDays(-1)), "anterior.pdf"));
        (await Documentacion()).SinArchivo.Should().BeEmpty();

        _documentos.ListaDocumentos.Add(Domain.Documentos.Documento.DeTrabajador(
            _trabajador.Id, _tipo.Id, Hoy, VigenciaDocumento.VenceEl(Hoy.AddDays(1))));
        var seccion = (await Documentacion()).Trabajadores.Single().Documentacion;
        seccion.TiposSinArchivo.Should().Equal(_tipo.Nombre);
        seccion.Documentos.Should().HaveCount(2).And.OnlyContain(d => d.Cobertura == CoberturaDeVisita.VenceAntes);
    }

    [Fact]
    public async Task La_cobertura_sin_archivo_avisa_incluso_si_no_caduca_y_desaparece_con_otra_copia_que_cubra()
    {
        Documento(esRenuncia: false);
        var visita = await Documentacion();
        visita.Trabajadores.Single().Documentacion.TiposSinArchivo.Should().Equal(_tipo.Nombre);
        visita.Trabajadores.Single().Documentacion.PeorEstado.Should().Be(EstadoDocumento.Vigente);

        _documentos.ListaDocumentos.Add(Domain.Documentos.Documento.DeTrabajador(
            _trabajador.Id, _tipo.Id, Hoy, VigenciaDocumento.VenceEl(_visita.FechaFin), "copia.pdf"));
        (await Documentacion()).SinArchivo.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_documento_que_no_es_renuncia_sigue_cubriendo_el_requisito()
    {
        Documento(esRenuncia: false);

        // «Sin caducidad» no se lista: el requisito está cubierto, ni Faltante ni nada.
        (await DocumentosDelTrabajador()).Should().NotContain(d => d.TipoDocumentoId == _tipo.Id);
    }

    [Fact]
    public async Task Un_documento_valido_cubre_el_requisito_aunque_haya_tambien_una_renuncia()
    {
        Documento(esRenuncia: true);
        Documento(esRenuncia: false);

        (await DocumentosDelTrabajador()).Should().NotContain(d => d.TipoDocumentoId == _tipo.Id);
    }

    private sealed class VisitasQueryContextFalso : IVisitasQueryContext
    {
        public List<Visita> ListaVisitas { get; } = [];
        public List<VisitaTrabajador> ListaVisitasTrabajadores { get; } = [];

        public IQueryable<Visita> Visitas => new TestAsyncQueryable<Visita>(ListaVisitas.AsQueryable());
        public IQueryable<VisitaTrabajador> VisitasTrabajadores => new TestAsyncQueryable<VisitaTrabajador>(ListaVisitasTrabajadores.AsQueryable());
    }
}
