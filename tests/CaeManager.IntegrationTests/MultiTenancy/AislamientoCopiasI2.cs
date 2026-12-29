using System.Security.Cryptography;
using CaeManager.Application.Common;
using CaeManager.Application.HerramientasPdf;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.FormulariosCentro;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.FormulariosCentro;
using CaeManager.Infrastructure.HerramientasPdf;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PdfSharp.Pdf;

namespace CaeManager.IntegrationTests.MultiTenancy;

public partial class AislamientoG2Tests
{
    // El registro entrega deliberadamente la copia pedida, incluso la ajena. La barrera que se mide
    // aquí es la del handler antes de abrir el archivo, independiente de la función de PostgreSQL.
    private async Task CopiasI2Async(HashSet<Type> verificadas)
    {
        var a = await CrearAsync(_propios, 1);
        var b = await CrearAsync(_ajenos, 2);
        var archivos = new ArchivosI2(a, b);
        var preparar = new PrepararUnionPdfQueryHandler(new DisponibilidadHerramientasPdf(), new InspectorI2());
        await ComprobarAsync(_propios, a, b, 1);
        await ComprobarAsync(_ajenos, b, a, 2);
        verificadas.Add(typeof(DescargarCopiaFormularioCentroTecQuery));

        async Task<CopiaI2> CrearAsync(Datos d, int paginas)
        {
            using var pdf = new PdfDocument();
            for (var i = 0; i < paginas; i++)
                pdf.AddPage();
            using var flujo = new MemoryStream();
            pdf.Save(flujo);
            var bytes = flujo.ToArray();
            var fila = new GeneracionFormularioCentroTec(d.TenantId, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
                d.Empresa.Id, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 1, "es",
                $"{d.TenantId:N}/copia.pdf", Convert.ToHexStringLower(SHA256.HashData(bytes)),
                d.UsuarioId, DateTime.UtcNow, false, []);
            // Proyección en memoria del doble de lectura. No se inserta ninguna generación en la base.
            await using var s = Abrir(d);
            s.Db.Entry(fila).Property(f => f.TenantId).CurrentValue = d.TenantId;
            return new(fila, bytes);
        }

        async Task ComprobarAsync(Datos d, CopiaI2 propia, CopiaI2 ajena, int paginas)
        {
            var usuario = new CurrentUserServiceFalso(d.UsuarioId, Roles.Administrador, d.TenantId,
                papel: PapelActivo.TenantDeOrigen);
            var memoria = new PresupuestoMemoriaDocumentos(Options.Create(new OpcionesPresupuestoMemoriaDocumentos()),
                TimeProvider.System);
            var descargar = new DescargarCopiaFormularioCentroTecQueryHandler(new AutorizacionInbound(usuario),
                new TenantActualAmbiental { TenantId = d.TenantId }, usuario, archivos, archivos, memoria);
            archivos.Aperturas.Clear();
            using var rechazo = await descargar.Handle(ajena.Consulta, default);
            rechazo.Should().BeNull();
            archivos.Aperturas.Should().BeEmpty();
            using var control = await descargar.Handle(propia.Consulta, default);
            control!.Pdf.Should().Equal(propia.Bytes);
            archivos.Aperturas.Should().Equal(propia.Fila.ArchivoUrl);

            // La preparación depende solo de los bytes. No se contabiliza como lectura por Tenant.
            var resultado = await preparar.Handle(new(control.Pdf, "copia.pdf"), default);
            resultado.EsExitoso.Should().BeTrue();
            resultado.Valor.NumeroPaginas.Should().Be(paginas);
        }
    }

    private sealed record CopiaI2(GeneracionFormularioCentroTec Fila, byte[] Bytes)
    {
        internal DescargarCopiaFormularioCentroTecQuery Consulta => new(Fila.ContratoAccesoId, Fila.RequisitoId, Fila.Id);
    }

    private sealed class ArchivosI2(params CopiaI2[] copias) : IDevolucionesFormularioCentroTec, IFileStorageService
    {
        internal List<string> Aperturas { get; } = [];
        public bool AdmiteOperacionIndependiente => true;

        public Task<EstadoDevolucionCentroTec?> ObtenerAsync(Guid generacionId, CancellationToken ct) =>
            Task.FromResult<EstadoDevolucionCentroTec?>(new(copias.Single(c => c.Fila.Id == generacionId).Fila, null, false));

        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default)
        {
            Aperturas.Add(identificador);
            return Task.FromResult<Stream>(new MemoryStream(copias.Single(c => c.Fila.ArchivoUrl == identificador).Bytes));
        }

        public Task<PaginaCopiasFormularioTec> ListarAsync(Guid tenantTecId, ObtenerCopiasFormularioCentroTecQuery consulta,
            CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> GuardarAsync(DevolucionFormularioCentroTec devolucion, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class InspectorI2 : IUnidorPdf
    {
        public Task<Result<InfoPdfParaUnir>> InspeccionarAsync(byte[] contenidoPdf, CancellationToken cancellationToken) =>
            Task.FromResult(new PdfSharpUnidorPdf(NullLogger<PdfSharpUnidorPdf>.Instance).Inspeccionar(contenidoPdf));
        public Task<Result<InfoPdfParaUnir>> InspeccionarParaFirmarAsync(byte[] contenidoPdf,
            CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<Result<PdfUnido>> UnirAsync(IReadOnlyList<byte[]> pdfs, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
