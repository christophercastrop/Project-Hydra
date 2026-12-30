using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class EvidenciasInboundBajoRuntimeTests
{
    /// <summary>
    /// Con el almacén de disco real: mientras falta la carpeta del Tenant de la Empresa contratista, o el archivo, el veredicto
    /// vencido sigue en ventana y no nace evidencia; al volver, nace una sola.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_veredicto_vencido_espera_a_la_carpeta_y_al_archivo_del_almacen(bool faltaLaCarpeta)
    {
        var reloj = await RelojDeVeredictos.FijarAsync(_cadena);
        var plazo = VeredictoInbound.VentanaDeshacer + TimeSpan.FromSeconds(1);
        await reloj.AvanzarAsync(-plazo);
        await using var contexto = AbrirContexto();
        var alta = await RegistroPrevio(contexto, Alcance(), reloj: reloj).Handle(new RegistrarVeredictoInboundCommand(
            _contrato.Id, _formacion, _tipoFormacionX, Vistas(_formacion), HuellaOriginal)
        { IdentidadVista = new("12345678Z"), Visualizacion = new(_usuarioLector, _formacion, HuellaOriginal) }, CancellationToken.None);
        alta.EsExitoso.Should().BeTrue();
        await reloj.AvanzarAsync(plazo);

        var carpeta = Path.Combine(_rutaArchivos, _contratista.Id.ToString("N"));
        var archivo = Path.Combine(_rutaArchivos, _referenciaOriginal);
        var (origen, aparte) = faltaLaCarpeta ? (carpeta, carpeta + "-aparte") : (archivo, archivo + "-aparte");
        Action<string, string> mover = faltaLaCarpeta ? Directory.Move : File.Move;

        mover(origen, aparte);
        await using (var cola = AbrirContexto())
        {
            var materializar = () => CrearMaterializacion(cola, cola, reloj).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);
            (await materializar.Should().ThrowAsync<IOException>("quien llama sigue viendo el fallo")).Which.Should()
                .BeOfType(faltaLaCarpeta ? typeof(DirectoryNotFoundException) : typeof(FileNotFoundException));
        }
        (await EstadoAsync()).Should().Be(EstadoVeredictoInbound.EnVentana);
        await using (var sinEvidencia = AbrirContexto())
            (await sinEvidencia.EvidenciasInbound.AnyAsync()).Should().BeFalse();

        mover(aparte, origen);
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
