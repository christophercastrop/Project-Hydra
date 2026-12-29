using System.Security.Cryptography;
using CaeManager.Application.Inbound.InformacionCentro;
using CaeManager.Domain.Inbound.InformacionCentro;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.IntegrationTests.Inbound.InformacionCentro;

public partial class InformacionCentroBajoRuntimeTests
{
    internal async Task<Type[]> DescargasI2Async()
    {
        var (norte, contenido) = await PublicarPdfRealAsync();
        await using var flujo = new MemoryStream(contenido);
        var clave = await Almacen(_tce.Id).GuardarAsync(flujo, "sur.pdf");
        var huella = Convert.ToHexString(SHA256.HashData(contenido)).ToLowerInvariant();
        Guid sur;
        await using (var contexto = Contexto(_tce.Id))
        {
            var documento = await contexto.DocumentosInformacionCentro.Include(d => d.Versiones)
                .SingleAsync(d => d.Id == _documentoSur);
            sur = documento.PublicarVersion(new VersionInformacionCentro.ArchivoPublicado(clave, "Sur.pdf", huella),
                "Información del sur", _usuarioTce, DateTime.UtcNow, _hoy).Id;
            await contexto.SaveChangesAsync();
        }
        (await SeDescargaAsync(_tec.Id, _usuarioTec, sur)).Should().BeFalse();
        (await SeDescargaAsync(_otroTec.Id, _usuarioOtroTec, norte)).Should().BeFalse();
        (await SeDescargaAsync(_tec.Id, _usuarioTec, norte)).Should().BeTrue();
        (await SeDescargaAsync(_otroTec.Id, _usuarioOtroTec, sur)).Should().BeTrue();
        return [typeof(DescargarInformacionCentroTecQuery)];
    }
}
