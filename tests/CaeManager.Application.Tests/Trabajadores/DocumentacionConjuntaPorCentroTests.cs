using CaeManager.Application.Documentos.Queries.ObtenerDocumentos;
using CaeManager.Application.Documentos.SituacionEnCentro;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Reportes;
using CaeManager.Application.Trabajadores.Queries.ObtenerDocumentacionPorCentroDeTrabajador;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;

namespace CaeManager.Application.Tests.Trabajadores;

public class DocumentacionConjuntaPorCentroTests
{
    private readonly MundoAcreditaciones _mundo = new();
    private readonly Centro _centro;
    private readonly Trabajador _ana;
    private readonly Trabajador _beto;
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly ConfiguracionQueryContextFalso _configuracion = new();

    public DocumentacionConjuntaPorCentroTests()
    {
        var empresaTitularDelCentro = Empresa.CrearComoContraparte("Naves Norte", "B12345674");
        _empresas.ListaEmpresas.Add(empresaTitularDelCentro);
        _centro = new Centro(empresaTitularDelCentro.Id, _mundo.EmpresaId, "Nave");
        _mundo.CentrosContexto.ListaCentros.Add(_centro);
        _ana = _mundo.Trabajador();
        _beto = _mundo.Trabajador("77189989B");
        _beto.CambiarTipoContratacion(TipoContratacion.Autonomo);
        _mundo.Asignacion(_ana, _centro);
        _mundo.Asignacion(_beto, _centro);
        _configuracion.ListaParametrosSistema.Add(new ParametroSistema(umbralAmbarDias: 30, umbralRojoDias: 7));
    }

    private ObtenerDocumentacionPorCentroDeTrabajadorQueryHandler Consulta(ISituacionDocumentosEnCentrosService situacion) =>
        new(_mundo.AsignacionesContexto, _mundo.CentrosContexto, _empresas, _mundo.TiposDocumentoContexto,
            _mundo.DocumentosContexto, _configuracion, _mundo.TrabajadoresContexto, new AlcanceDatosServiceFalso(), situacion);

    [Fact]
    public async Task Sin_Centro_explicito_la_ficha_ignora_los_Trabajadores_adicionales_aunque_sean_visibles()
    {
        var consulta = Consulta(new SituacionDocumentosSinDatos());
        var solicitud = new ObtenerDocumentacionPorCentroDeTrabajadorQuery(_ana.Id) { TrabajadorIdsAdicionales = [_beto.Id] };

        var ficha = (await consulta.Handle(solicitud, default)).Should().ContainSingle().Which;
        ficha.TrabajadorId.Should().BeNull();
        var lote = await consulta.Handle(solicitud with { CentroId = _centro.Id }, default);
        lote.Select(f => f.TrabajadorId).Should().BeEquivalentTo(new Guid?[] { _ana.Id, _beto.Id });
        ficha.AsignacionId.Should().Be(lote.Single(f => f.TrabajadorId == _ana.Id).AsignacionId);
    }

    [Fact]
    public async Task La_serie_y_la_reclamacion_de_un_documento_ausente_no_se_extienden_al_otro_Trabajador()
    {
        var contrato = _mundo.Tipo(RequisitoDocumental.Si, nombre: "Contrato de trabajo");
        contrato.EstablecerTiposContratacionDeSerie(TiposContratacion.CuentaAjena);
        var comun = _mundo.Tipo(RequisitoDocumental.Si);
        var aviso = new UltimaReclamacionDocumentoDto(new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc), true);
        var consulta = Consulta(new ReclamacionDeAusente(_beto.Id, comun.Id, aviso));

        var lote = await consulta.Handle(new ObtenerDocumentacionPorCentroDeTrabajadorQuery(_ana.Id)
        {
            CentroId = _centro.Id,
            TrabajadorIdsAdicionales = [_beto.Id]
        }, default);

        var deAna = lote.Single(f => f.TrabajadorId == _ana.Id).Documentos;
        deAna.Should().Contain(d => d.TipoDocumentoId == contrato.Id);
        deAna.Single(d => d.TipoDocumentoId == comun.Id).UltimaReclamacion.Should().BeNull();
        var deBeto = lote.Single(f => f.TrabajadorId == _beto.Id).Documentos.Should().ContainSingle().Which;
        deBeto.TipoDocumentoId.Should().Be(comun.Id);
        deBeto.UltimaReclamacion.Should().Be(aviso);
    }

    [Theory]
    [InlineData(9, EstadoDocumento.EnToleranciaMensual, 1)]
    [InlineData(10, EstadoDocumento.Vencido, 0)]
    public async Task El_plazo_mensual_es_comun_pero_solo_el_segundo_Trabajador_tiene_la_acreditacion_pendiente(
        int dias, EstadoDocumento estado, int alDia)
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojDelCentro());
        _configuracion.ListaParametrosSistema.Single().Actualizar(30, 7, 9);
        var tipo = new TipoDocumento("Formación", 1, false, 1, AmbitoAplicacion.Trabajador, RequisitoDocumental.Si);
        _mundo.TiposDocumentoContexto.ListaTiposDocumento.Add(tipo);
        _mundo.TiposDocumentoContexto.ListaTiposDocumentoCentros.Add(
            new TipoDocumentoCentro(tipo.Id, _centro.Id, bloqueaAcceso: true));
        var plataforma = _mundo.AccesoPlataforma(_centro);
        var vence = DiaDeNegocio.Hoy().AddDays(-dias);
        var deAna = Documento.DeTrabajador(_ana.Id, tipo.Id, vence.AddMonths(-1), VigenciaDocumento.VenceEl(vence));
        var deBeto = Documento.DeTrabajador(_beto.Id, tipo.Id, vence.AddMonths(-1), VigenciaDocumento.VenceEl(vence));
        _mundo.DocumentosContexto.ListaDocumentos.AddRange([deAna, deBeto]);
        _mundo.DocumentosContexto.ListaAcreditacionesDocumentoPlataforma.Add(
            new AcreditacionDocumentoPlataforma(deBeto.Id, plataforma.Id));

        var lote = await Consulta(new SituacionDocumentosSinDatos()).Handle(
            new ObtenerDocumentacionPorCentroDeTrabajadorQuery(_ana.Id)
            {
                CentroId = _centro.Id,
                TrabajadorIdsAdicionales = [_beto.Id]
            }, default);

        var ana = lote.Single(f => f.TrabajadorId == _ana.Id);
        var beto = lote.Single(f => f.TrabajadorId == _beto.Id);
        ana.Documentos.Single().DocumentoId.Should().Be(deAna.Id);
        beto.Documentos.Single().DocumentoId.Should().Be(deBeto.Id);
        foreach (var fila in lote)
        {
            fila.Documentos.Single().Estado.Should().Be(estado);
            fila.Cumplimiento.Should().Be(new FraccionCumplimiento(alDia, 1));
        }
        ana.CumplimientoEnElCentro.Should().Be(new FraccionCumplimiento(alDia, 1));
        beto.CumplimientoEnElCentro.Should().Be(new FraccionCumplimiento(0, 1));
    }

    private sealed class RelojDelCentro : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 3, 15, 12, 0, 0, TimeSpan.Zero);
    }

    private sealed class ReclamacionDeAusente(Guid trabajador, Guid tipo, UltimaReclamacionDocumentoDto aviso)
        : ISituacionDocumentosEnCentrosService
    {
        public Task<SituacionDocumentosEnCentros> CargarAsync(
            IReadOnlyCollection<Guid> centroIds, IReadOnlyCollection<Guid> documentoIds,
            IReadOnlyCollection<Guid> trabajadorIdsConAusentes, IReadOnlyCollection<Guid> tipoDocumentoIdsDeAusentes,
            CancellationToken cancellationToken) =>
            Task.FromResult(trabajadorIdsConAusentes.Contains(trabajador) && tipoDocumentoIdsDeAusentes.Contains(tipo)
                ? new SituacionDocumentosEnCentros(
                    new Dictionary<(Guid, Guid), IReadOnlyList<AcreditacionResumenDto>>(),
                    new Dictionary<Guid, UltimaReclamacionDocumentoDto>(),
                    new Dictionary<(Guid, Guid), UltimaReclamacionDocumentoDto> { [(trabajador, tipo)] = aviso })
                : SituacionDocumentosEnCentros.Vacia);
    }
}
