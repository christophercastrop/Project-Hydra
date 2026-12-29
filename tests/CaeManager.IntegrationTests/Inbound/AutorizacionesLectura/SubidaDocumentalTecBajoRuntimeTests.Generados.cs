using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Plantillas;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class SubidaDocumentalTecBajoRuntimeTests
{
    [Fact]
    public async Task Subir_por_el_contrato_B_da_de_alta_otro_documento_sin_renovar_el_PDF_generado_para_A()
    {
        var filaB = await PrepararAsync(Tce, Tec, "Norte", "Ana");
        var (contratoA, pdfA) = await GenerarParaOtroContratoAsync(filaB);

        // Mismos Tenants, Trabajador y tipo. Lo que cambia entre los contratos es el Cliente empresarial.
        await using var destino = Runtime(Tce);
        var lector = new LectorDocumentosInboundEnBase(destino);
        (await lector.DocumentosAutorizadosAsync(contratoA)).Select(d => d.DocumentoId).Should().Equal(pdfA.Id);
        (await lector.DocumentosAutorizadosAsync(filaB.ContratoAccesoId)).Should().BeEmpty();

        using var tenant = AmbitoTenantExplicito.Establecer(Tec.Id);
        await using var proveedor = Aplicacion(Tec);
        await using var ambito = proveedor.CreateAsyncScope();
        var emisor = ambito.ServiceProvider.GetRequiredService<ISender>();
        var pendiente = (await emisor.Send(new ObtenerRequerimientosTecQuery())).Single(f => f.Id == filaB.Id);
        pendiente.Estado.Should().Be(EstadoRequerimientoTecSinVeredicto.PendienteDeSubir);
        pendiente.AdmiteSubida.Should().BeTrue();
        (await SubirAsync(ambito.ServiceProvider, pendiente.Id)).Resultado.Should().Be(ResultadoSubidaTec.Subido);

        await using var origen = Runtime(Tec);
        var originales = await origen.Documentos.AsNoTracking().ToListAsync();
        originales.Should().HaveCount(2);
        var anterior = originales.Single(d => d.Id == pdfA.Id);
        anterior.Version.Should().Be(pdfA.Version);
        anterior.ArchivoUrl.Should().Be(pdfA.ArchivoUrl);
        anterior.SustituidoEnUtc.Should().BeNull();
        anterior.SustituidoPorDocumentoId.Should().BeNull();
        var nuevo = originales.Single(d => d.Id != pdfA.Id);
        nuevo.TrabajadorId.Should().Be(pdfA.TrabajadorId);
        nuevo.TipoDocumentoId.Should().Be(pdfA.TipoDocumentoId);
        nuevo.ArchivoUrl.Should().Be(_almacen.Archivos.Keys.Single());
        (await lector.DocumentosAutorizadosAsync(contratoA)).Select(d => d.DocumentoId).Should().Contain(pdfA.Id);
        (await lector.DocumentosAutorizadosAsync(filaB.ContratoAccesoId)).Select(d => d.DocumentoId).Should().Equal(nuevo.Id);
        (await lector.ArchivoAutorizadoAsync(filaB.ContratoAccesoId, pdfA.Id)).Should().BeNull();
    }

    private async Task<(Guid Contrato, Documento Pdf)> GenerarParaOtroContratoAsync(RequerimientoTecDto filaB)
    {
        const string cifA = "B10380210";
        await using var destino = Runtime(Tce);
        var contratoB = await destino.ContratosAcceso.SingleAsync(c => c.Id == filaB.ContratoAccesoId);
        var empresaA = Empresa.CrearComoCliente("Cliente empresarial A", cifA, false, null, null);
        var centroA = new Centro(empresaA.Id, empresaA.Id, "Nave A");
        destino.Empresas.Add(empresaA);
        destino.Centros.Add(centroA);
        await destino.SaveChangesAsync();
        var contratoA = ContratoAcceso.Crear(empresaA.Id, centroA.Id, contratoB.EmpresaContratistaId, Hoy.AddDays(-10), null, null);
        contratoA.VincularTenantContratista(Tec.Id);
        destino.ContratosAcceso.Add(contratoA);
        await destino.SaveChangesAsync();
        await PedidosDelCentroDePrueba.PedirAsync(destino, centroA.Id,
            new PedidosDelCentroDePrueba.Tipo(filaB.TipoDocumentoNombre, AmbitoAplicacion.Trabajador, SensibilidadDocumental.DatosPersonales));

        await using var origen = Runtime(Tec);
        var trabajador = await origen.Trabajadores.SingleAsync(t => t.Id == filaB.SujetoId);
        var tipo = await origen.TiposDocumento.SingleAsync(t => t.Nombre == filaB.TipoDocumentoNombre);
        var contraparteA = Empresa.CrearComoCliente("Contraparte A", cifA, false, null, null);
        var centro = new Centro(contraparteA.Id, trabajador.EmpresaId!.Value, "Nave A");
        var plantilla = new PlantillaDocumento(OrigenPlantilla.Externa, "Entrega", AmbitoAplicacion.Trabajador,
            FormatoOrigenPlantilla.PdfVisual, tipo.Id);
        origen.Empresas.Add(contraparteA);
        origen.Centros.Add(centro);
        origen.PlantillasDocumento.Add(plantilla);
        origen.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
            Tce.Id, contratoA.Id, centroA.Id, trabajador.Id, Tec.Usuario, DateTime.UtcNow));
        await origen.SaveChangesAsync();
        (await ConfirmacionAsignacionesDePrueba.ConfirmarPendientesAsync(Cadena, Tec.Id)).Should().Be(1);

        var version = new PlantillaDocumentoVersion(plantilla.Id, 1, $"{Tec.Id:N}/plantilla.pdf", new string('a', 64));
        version.EstablecerElementos([
            new(version.Id, TipoElementoPlantilla.Texto, 1, 0, 0, 10, 10, "Centro", FuenteDatoPlantilla.CentroNombre),
            new(version.Id, TipoElementoPlantilla.Firma, 1, 0, 20, 10, 10, "Firma", rolFirmante: RolFirmantePlantilla.Trabajador)]);
        var pdf = Documento.DeTrabajador(trabajador.Id, tipo.Id, Hoy, VigenciaDocumento.NoCaduca, $"{Tec.Id:N}/generado.pdf");
        origen.PlantillasDocumentoVersion.Add(version);
        origen.Documentos.Add(pdf);
        origen.DocumentosGenerados.Add(new(version.Id, pdf.Id, "{}", Tec.Usuario, DateTime.UtcNow,
            trabajadorId: trabajador.Id, empresaId: centro.EmpresaId, centroId: centro.Id));
        await origen.SaveChangesAsync();
        return (contratoA.Id, pdf);
    }
}
