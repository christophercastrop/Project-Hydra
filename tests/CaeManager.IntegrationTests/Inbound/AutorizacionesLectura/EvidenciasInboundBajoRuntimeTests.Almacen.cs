using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class EvidenciasInboundBajoRuntimeTests
{
    /// <summary>
    /// Con el almacén de disco real: mientras falta la carpeta del Tenant de la Empresa contratista, el veredicto vencido sigue en
    /// ventana; al volver, nace su evidencia. Si lo que falta es el archivo, se descarta.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_veredicto_vencido_espera_a_la_carpeta_del_almacen_pero_no_a_un_archivo_que_falta(bool faltaLaCarpeta)
    {
        var reloj = await RelojDeVeredictos.FijarAsync(_cadena);
        var plazo = VeredictoInbound.VentanaDeshacer + TimeSpan.FromSeconds(1);
        await reloj.AvanzarAsync(-plazo);
        await using var contexto = AbrirContexto();
        var alta = await RegistroPrevio(contexto, Alcance(), reloj: reloj).Handle(new RegistrarVeredictoInboundCommand(
            _contrato.Id, _formacion, _tipoFormacionX, Vistas(_formacion), HuellaOriginal), CancellationToken.None);
        alta.EsExitoso.Should().BeTrue();
        await reloj.AvanzarAsync(plazo);

        var carpeta = Path.Combine(_rutaArchivos, _contratista.Id.ToString("N"));
        var aparte = carpeta + "-aparte";
        if (!faltaLaCarpeta)
        {
            File.Delete(Path.Combine(_rutaArchivos, _referenciaOriginal));
            await using var sinArchivo = AbrirContexto();
            (await CrearMaterializacion(sinArchivo, sinArchivo, reloj).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None))
                .Valor.Should().Be(0);
            (await EstadoAsync()).Should().Be(EstadoVeredictoInbound.Descartado);
            return;
        }

        Directory.Move(carpeta, aparte);
        await using (var cola = AbrirContexto())
        {
            var materializar = () => CrearMaterializacion(cola, cola, reloj).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);
            await materializar.Should().ThrowAsync<DirectoryNotFoundException>("quien llama sigue viendo el fallo");
        }
        (await EstadoAsync()).Should().Be(EstadoVeredictoInbound.EnVentana);

        Directory.Move(aparte, carpeta);
        await using (var cola = AbrirContexto())
            (await CrearMaterializacion(cola, cola, reloj).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None)).Valor.Should().Be(1);
        (await EstadoAsync()).Should().Be(EstadoVeredictoInbound.Materializado);
        await using var lectura = AbrirContexto();
        (await lectura.EvidenciasInbound.CountAsync(e => e.DocumentoOrigenId == _formacion)).Should().Be(1);

        async Task<EstadoVeredictoInbound> EstadoAsync()
        {
            await using var db = AbrirContexto();
            return await db.VeredictosInbound.Where(v => v.Id == alta.Valor).Select(v => v.Estado).SingleAsync();
        }
    }
}
