using CaeManager.Infrastructure.Persistence.Seed;
using Microsoft.Playwright;

namespace CaeManager.E2ETests;

[Collection("AppCollection")]
public class VisorValidacionInboundE2ETests(WebAppFixture fixture)
{
    // El módulo lo sirve la aplicación. Chromium abre el PDF con su lector y decodifica las imágenes.
    // El segundo PDF procede de otro origen interceptado localmente. Su DOM es inaccesible incluso
    // en versiones que todavía exponen un embed. El recorrido con el endpoint real está en CarneYPorteriaInboundE2ETests.
    [Fact]
    public async Task La_carga_del_PDF_no_depende_del_DOM_del_lector_y_las_imagenes_deben_decodificarse()
    {
        await using var navegador = await fixture.LanzarChromiumConLectorDePdfAsync();
        await using var contexto = await navegador.NewContextAsync();
        var pagina = await contexto.NewPageAsync();
        var prueba = $"{fixture.BaseUrl}/prueba-visor";
        await pagina.RouteAsync(prueba, ruta => ruta.FulfillAsync(new() { ContentType = "text/html", Body = "<!doctype html><body></body>" }));
        var pdf = InboundDemoPdf.Generar("Original de prueba");
        foreach (var url in new[] { $"{prueba}.pdf", "https://lector.invalid/prueba-visor.pdf" })
            await pagina.RouteAsync(url, ruta => ruta.FulfillAsync(new() { ContentType = "application/pdf", BodyBytes = pdf }));
        await pagina.GotoAsync(prueba);

        var resultados = await pagina.EvaluateAsync<bool[]>("""
            async () => {
                const { contenidoVisible } = await import('/js/visor-validacion-inbound.js');
                async function cargar(src, imagen) {
                    const marco = document.createElement('iframe');
                    const carga = new Promise(resolve => marco.onload = () => resolve());
                    marco.src = src;
                    document.body.append(marco);
                    await carga;
                    const valido = await contenidoVisible(marco, imagen);
                    marco.remove();
                    return valido;
                }
                const lienzo = document.createElement('canvas');
                return [
                    await cargar('/prueba-visor.pdf', false),
                    await cargar('https://lector.invalid/prueba-visor.pdf', false),
                    await cargar(URL.createObjectURL(await new Promise(r => lienzo.toBlob(r, 'image/png'))), true),
                    await cargar(URL.createObjectURL(await new Promise(r => lienzo.toBlob(r, 'image/jpeg'))), true),
                    await cargar(URL.createObjectURL(new Blob(['roto'], {type: 'image/png'})), true)
                ];
            }
            """).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(new[] { true, true, true, true, false }, resultados);
    }
}
