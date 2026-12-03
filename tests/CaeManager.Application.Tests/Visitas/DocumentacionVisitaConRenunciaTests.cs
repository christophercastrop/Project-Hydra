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

    private async Task<IReadOnlyList<DocumentoVisitaItemDto>> DocumentosDelTrabajador()
    {
        var documentacion = await new ObtenerDocumentacionVisitaQueryHandler(
                _visitas, _centros, _documentos, _tipos, _trabajadores, _empresas, _configuracion, new AlcanceDatosServiceFalso())
            .Handle(new ObtenerDocumentacionVisitaQuery(_visita.Id), CancellationToken.None);
        return documentacion!.Trabajadores.Single().Documentacion.Documentos;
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
