using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Importacion.Queries;
using CaeManager.Infrastructure.Importacion;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PaginaImportacion = CaeManager.Web.Features.Importacion.Pages.Importacion;

namespace CaeManager.Web.Tests;

public partial class ImportarClientesGen2Tests
{
    [Theory]
    [InlineData("filas", "máximo de filas", LogLevel.Warning)]
    [InlineData("celdas", "máximo de celdas", LogLevel.Warning)]
    [InlineData("inspector", "No pudimos leer este archivo", LogLevel.Warning)]
    [InlineData("otra", "No pudimos leer este archivo", LogLevel.Error)]
    public async Task El_rechazo_se_registra_con_el_nivel_y_el_limite_correspondientes_sin_adjuntar_excepciones(string caso, string textoEsperado, LogLevel nivel)
    {
        var registro = Services.CapturarRegistroM9<PaginaImportacion>();
        var escenario = new Escenario
        {
            Interceptar = peticion => peticion is AnalizarPlantillaClientesQuery
                ? Task.FromException<object?>(caso switch
                {
                    "filas" => new LimiteHojaImportacionException(true),
                    "celdas" => new LimiteHojaImportacionException(false),
                    "inspector" => new ArchivoRechazadoException("dato privado"),
                    _ => new InvalidDataException("fallo real del analisis")
                })
                : null
        };
        var (cut, _) = Renderizar(escenario);
        await Pulsar(cut, "Continuar con Plantilla de Clientes");
        await Subir(cut, "privado.xlsx", "datos");
        registro.Entradas.Should().ContainSingle().Which.Nivel.Should().Be(nivel);
        registro.DebeEstarLimpioDeDatosPersonales("privado", "fallo real del analisis");
        if (caso is "filas" or "celdas")
            registro.ComprobarDiagnostico(nivel, typeof(LimiteHojaImportacionException),
                "Archivo de importación rechazado:", $"Limite={caso}");
        else if (caso == "otra")
            registro.ComprobarDiagnostico(nivel, typeof(InvalidDataException), "Error al analizar un archivo");
        cut.Find(".alerta-formulario").TextContent.Should().Contain(textoEsperado);
    }

    [Fact]
    public async Task Sin_hueco_para_analizar_se_rechaza_con_el_aviso_y_sin_llamar_al_analisis()
    {
        Services.Configure<OpcionesLimitesImportacion>(o => { o.AnalisisConcurrentes = 1; o.EsperaSegundos = 0; });
        var analizado = false;
        var escenario = new Escenario
        {
            Interceptar = peticion =>
            {
                analizado |= peticion is AnalizarPlantillaClientesQuery;
                return null;
            }
        };
        var (cut, _) = Renderizar(escenario);
        using var ocupado = await cut.Services.GetRequiredService<LimitadorAnalisisImportacion>().IntentarEntrarAsync(TenantImportacion);
        ocupado.Should().NotBeNull();
        await Pulsar(cut, "Continuar con Plantilla de Clientes");
        await Subir(cut, "datos.xlsx", "datos");

        cut.Find(".alerta-formulario").TextContent.Should().Contain("demasiados análisis");
        analizado.Should().BeFalse();
    }

    [Fact]
    public async Task Sin_tenant_resuelto_se_rechaza_sin_reservar_hueco_y_sin_llamar_al_analisis()
    {
        Services.Configure<OpcionesLimitesImportacion>(o => { o.AnalisisConcurrentes = 1; o.EsperaSegundos = 0; });
        var analizado = false;
        var escenario = new Escenario
        {
            Interceptar = peticion =>
            {
                analizado |= peticion is AnalizarPlantillaClientesQuery;
                return null;
            }
        };
        var (cut, _) = Renderizar(escenario);
        ((TenantEfectivoDePrueba)cut.Services.GetRequiredService<ITenantActual>()).TenantId = null;
        await Pulsar(cut, "Continuar con Plantilla de Clientes");
        await Subir(cut, "datos.xlsx", "datos");

        cut.Find(".alerta-formulario").TextContent.Should().Contain("con qué organización trabajas");
        analizado.Should().BeFalse();
        using var libre = await cut.Services.GetRequiredService<LimitadorAnalisisImportacion>().IntentarEntrarAsync(Guid.NewGuid());
        libre.Should().NotBeNull("rechazar por falta de Tenant no debe ocupar el único hueco global");
    }

    [Fact]
    public async Task El_hueco_se_libera_aunque_el_analisis_falle()
    {
        Services.Configure<OpcionesLimitesImportacion>(o => { o.AnalisisConcurrentes = 1; o.EsperaSegundos = 0; });
        var escenario = new Escenario
        {
            Interceptar = peticion => peticion is AnalizarPlantillaClientesQuery
                ? Task.FromException<object?>(new ArchivoRechazadoException("x"))
                : null
        };
        var (cut, _) = Renderizar(escenario);
        await Pulsar(cut, "Continuar con Plantilla de Clientes");
        await Subir(cut, "datos.xlsx", "datos");

        using var libre = await cut.Services.GetRequiredService<LimitadorAnalisisImportacion>().IntentarEntrarAsync(TenantImportacion);
        libre.Should().NotBeNull("el permiso del análisis fallido debe haberse devuelto");
    }
}
