using CaeManager.Application.Documentos.Queries.ObtenerDocumentoPorId;
using CaeManager.Application.Documentos.Queries.ObtenerFichaDocumento360;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Reportes;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Documentos;

/// <summary>Cada versión de la ficha lleva su enlace al archivo: no se ofrece la que quien mira no puede leer.</summary>
public class ObtenerFichaDocumento360VersionesTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task No_sale_la_version_hecha_para_otro_Cliente_empresarial_y_las_demas_conservan_su_nombre(bool hayUnaDeOtro)
    {
        var empresa = new Empresa("Contratista Norte S.L.", "B10380186");
        var tipo = new TipoDocumento("Entrega de normas", 12, aplicaVencimientoAutomatico: true, orden: 1, AmbitoAplicacion.Empresa);
        var emision = new DateOnly(2026, 11, 2);
        var versiones = Enumerable.Range(0, 3).Select(i =>
        {
            var documento = Documento.DeEmpresa(empresa.Id, tipo.Id, emision, VigenciaDocumento.NoCaduca, $"normas-{i}.pdf");
            typeof(EntidadBase).GetProperty(nameof(EntidadBase.CreadoEnUtc))!
                .SetValue(documento, new DateTime(2026, 11, 2, 8 + i, 0, 0, DateTimeKind.Utc));
            return documento;
        }).ToArray();
        // Se abre desde la primera, ya sustituida: su ficha enseña las otras versiones y no calcula en qué Centros se exige.
        versiones[0].SustituirPor(versiones[2], MotivoSustitucionDocumento.SubidaNueva, new DateTime(2026, 11, 2, 12, 0, 0, DateTimeKind.Utc));

        var documentos = new DocumentosQueryContextFalso();
        documentos.ListaDocumentos.AddRange(versiones);
        var tipos = new TiposDocumentoQueryContextFalso();
        tipos.ListaTiposDocumento.Add(tipo);
        var empresas = new EmpresasQueryContextFalso();
        empresas.ListaEmpresas.Add(empresa);
        var configuracion = new ConfiguracionQueryContextFalso();
        configuracion.ListaParametrosSistema.Add(new ParametroSistema(30, 7));
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: true)
        {
            DocumentosHechosParaOtroCliente = hayUnaDeOtro ? [versiones[1].Id] : []
        };
        var cabecera = await new ObtenerDocumentoPorIdQueryHandler(documentos, empresas, null!, tipos, null!, null!, alcance)
            .Handle(new ObtenerDocumentoPorIdQuery(versiones[0].Id), CancellationToken.None);

        var ficha = await new ObtenerFichaDocumento360QueryHandler(
                new MediatorFalso { Respuesta = cabecera }, documentos, tipos, null!, null!, null!, empresas, null!, configuracion, null!, alcance)
            .Handle(new ObtenerFichaDocumento360Query(versiones[0].Id), CancellationToken.None);

        ficha!.Versiones.Select(v => v.Id).Should().BeEquivalentTo(
            hayUnaDeOtro ? [versiones[0].Id, versiones[2].Id] : versiones.Select(v => v.Id));
        ficha.Versiones.Single(v => v.Id == versiones[2].Id).NombreArchivo.Should().EndWith("_v3.pdf");
    }
}
