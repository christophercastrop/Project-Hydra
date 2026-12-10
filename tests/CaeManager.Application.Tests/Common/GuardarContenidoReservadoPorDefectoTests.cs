using CaeManager.Application.Common;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Common;

/// <summary>
/// La implementación por defecto de <see cref="IFileStorageService.GuardarContenidoReservadoAsync"/>, la que heredan todos los
/// dobles de prueba que solo implementan <see cref="IFileStorageService.GuardarAsync"/>: guarda los mismos bytes por esa vía y
/// no toca el contenido de quien llama.
/// </summary>
public class GuardarContenidoReservadoPorDefectoTests
{
    [Fact]
    public async Task Los_dobles_guardan_el_contenido_reservado_por_su_guardado_de_flujo_sin_tocarlo()
    {
        IFileStorageService almacen = new FileStorageServiceFalso();
        var contenido = "%PDF-1.4 contenido reservado"u8.ToArray();
        var original = contenido.ToArray();

        var clave = await almacen.GuardarContenidoReservadoAsync(contenido, "informe.pdf");

        await using var abierto = await almacen.AbrirAsync(clave);
        using var leido = new MemoryStream();
        await abierto.CopyToAsync(leido);
        leido.ToArray().Should().Equal(original);
        contenido.Should().Equal(original, "el contenido sigue siendo de quien llama");
        ((FileStorageServiceFalso)almacen).ArchivosGuardados.Should().Be(1);
    }

    [Fact]
    public async Task Sin_contenido_falla_antes_de_guardar_nada()
    {
        var falso = new FileStorageServiceFalso();
        IFileStorageService almacen = falso;

        await FluentActions.Awaiting(() => almacen.GuardarContenidoReservadoAsync(null!, "informe.pdf"))
            .Should().ThrowAsync<ArgumentNullException>();
        falso.ArchivosGuardados.Should().Be(0);
    }
}
