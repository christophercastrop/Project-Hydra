using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerLecturaInbound;
using CaeManager.Domain.Documentos;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class LecturaInboundBajoRuntimeTests
{
    [Fact]
    public async Task Tras_revocar_la_lectura_las_tres_consultas_dejan_de_entregar_documentos()
    {
        // El original de la siembra usa una ruta abreviada. La apertura exige la carpeta real del Tenant propietario.
        var referencia = $"{_contratista.Id:N}/empresa.pdf";
        var documento = Documento.DeEmpresa(_empresaPropia, _tipoDeEmpresa, _hoy, VigenciaDocumento.NoCaduca, referencia);
        await using (var tec = Contexto(_contratista.Id, _usuarioContratista))
        {
            tec.Documentos.Add(documento);
            await tec.SaveChangesAsync();
        }

        var usuario = new CurrentUserServiceFalso(_usuarioLector, Roles.GestorCae, tenantOrigenId: _lector.Id,
            papel: PapelActivo.TenantDeOrigen);
        await using var tce = Contexto(_lector.Id, usuarioActual: usuario);
        var visibilidad = new AlcanceDatosServiceFalso(clienteIds: [_vigente.ClienteEmpresarialId]);
        var lector = new LectorDocumentosInboundEnBase(tce);
        var capacidad = new AutorizacionInbound(usuario);
        var originales = new OriginalesDePrueba();
        var permiso = new ObtenerAutorizacionInboundQueryHandler(tce, visibilidad, usuario, lector, capacidad);
        var listado = new ObtenerDocumentosInboundQueryHandler(tce, visibilidad, usuario, lector, capacidad, tce, tce);
        var apertura = new ObtenerArchivoInboundQueryHandler(tce, visibilidad, usuario, lector, originales, capacidad, tce, tce);
        var autorizacion = new ObtenerAutorizacionInboundQuery(_vigente.Id);
        var documentos = new ObtenerDocumentosInboundQuery(_vigente.Id);
        var archivo = new ObtenerArchivoInboundQuery(_vigente.Id, documento.Id);

        (await permiso.Handle(autorizacion, CancellationToken.None))!.VigenteHoy.Should().BeTrue();
        (await listado.Handle(documentos, CancellationToken.None))!.Should().ContainSingle(d => d.DocumentoId == documento.Id);
        (await apertura.Handle(archivo, CancellationToken.None))!.Contenido.Should().Equal(1, 2, 3);
        originales.Aperturas.Should().Equal(referencia);

        await using (var tec = Contexto(_contratista.Id, _usuarioContratista))
        {
            var consentimiento = await tec.ConsentimientosLecturaDocumental.SingleAsync(c => c.Id == _consentimiento);
            consentimiento.Revocar(_usuarioContratista, DateTime.UtcNow);
            await tec.SaveChangesAsync();
        }

        (await permiso.Handle(autorizacion, CancellationToken.None)).Should().BeNull();
        (await listado.Handle(documentos, CancellationToken.None)).Should().BeNull();
        (await apertura.Handle(archivo, CancellationToken.None)).Should().BeNull();
        // Una lista de un elemento: con un solo texto más, Equal lo leería como un segundo elemento esperado y no como motivo.
        originales.Aperturas.Should().Equal(new[] { referencia }, "la revocación impide una segunda apertura");
    }

    private sealed class OriginalesDePrueba : IAlmacenOriginalesInbound
    {
        public List<string> Aperturas { get; } = [];

        public Task<Stream> AbrirOriginalAsync(ArchivoInboundDto archivo, CancellationToken cancellationToken = default)
        {
            Aperturas.Add(archivo.ArchivoUrl!);
            return Task.FromResult<Stream>(new MemoryStream([1, 2, 3]));
        }
    }
}
