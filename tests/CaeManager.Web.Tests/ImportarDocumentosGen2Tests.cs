using Microsoft.Extensions.Logging;
using System.Reflection;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Importacion;
using CaeManager.Application.Importacion.Queries.ObtenerHistorialImportaciones;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Documentos.Pages;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using PaginaImportacion = CaeManager.Web.Features.Importacion.Pages.Importacion;

namespace CaeManager.Web.Tests;

public class ImportarDocumentosGen2Tests : BunitContext
{
    private sealed class MediadorHistorialVacio(Exception? fallo = null) : IMediator
    {
        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            if (request is ObtenerHistorialImportacionesQuery)
                return fallo is null
                    ? Task.FromResult((TResponse)(object)(IReadOnlyList<HistorialImportacionDto>)[])
                    : Task.FromException<TResponse>(fallo);

            throw new NotSupportedException($"Petición no prevista en este test: {request.GetType().Name}.");
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }

    /// <summary>La página lee el archivo con reserva del presupuesto de memoria del proceso (T8b H3); aquí, el real por defecto.</summary>
    private static CaeManager.Application.Common.IPresupuestoMemoriaDocumentos PresupuestoMemoria() =>
        new CaeManager.Application.Common.PresupuestoMemoriaDocumentos(
            Microsoft.Extensions.Options.Options.Create(new CaeManager.Application.Common.OpcionesPresupuestoMemoriaDocumentos()), TimeProvider.System);

    private IRenderedComponent<PaginaImportacion> RenderizarAsistenteDocumentos(bool entradaDocumental = true, Exception? falloHistorial = null)
    {
        Services.AddOptions<CaeManager.Infrastructure.Importacion.OpcionesLimitesImportacion>();
        Services.AddSingleton<CaeManager.Infrastructure.Importacion.LimitadorAnalisisImportacion>();
        Services.AddSingleton<CaeManager.Application.Importacion.IPlantillaCaeCompletaConfigurada>(_ => new PlantillaCaeConfiguradaSiempre());
        Services.AddSingleton<ITenantActual>(new TenantEfectivoDePrueba(Guid.NewGuid()));
        Services.AddScoped<IMediator>(_ => new MediadorHistorialVacio(falloHistorial));
        Services.AddScoped<ToastService>();
        Services.AddScoped<PuertaAccesoDatos>();
        Services.AddSingleton(PresupuestoMemoria());
        Services.AddLogging();
        JSInterop.Mode = JSRuntimeMode.Loose; // la página monta TituloDePaginaSinPrerender, que importa un módulo JS
        Services.AddLocalization();
        Services.GetRequiredService<NavigationManager>().NavigateTo(
            entradaDocumental ? "importacion?plantilla=documentos&flujo=documentos" : "importacion?plantilla=documentos");

        return Render<PaginaImportacion>();
    }

    [Fact]
    public void Si_falla_el_historial_registra_el_diagnostico()
    {
        var registro = Services.CapturarRegistroM9<PaginaImportacion>();
        RenderizarAsistenteDocumentos(falloHistorial: new InvalidOperationException(ComprobacionDeRegistroM9.CorreoDePrueba));

        registro.ComprobarDiagnostico(LogLevel.Warning, typeof(InvalidOperationException), "Importación no pudo leer el historial de importaciones.");
    }

    [Fact]
    public void La_ruta_de_Documentos_redirige_al_asistente_y_las_dos_siguen_exigiendo_carga_masiva()
    {
        Render<ImportarDocumentos>();

        Services.GetRequiredService<NavigationManager>().Uri.Should().EndWith(
            "/importacion?plantilla=documentos&flujo=documentos", "la ruta documental marca explícitamente su entrada");

        foreach (var pagina in new[] { typeof(ImportarDocumentos), typeof(PaginaImportacion) })
            pagina.GetCustomAttributes<AuthorizeAttribute>(inherit: true)
                .Should().ContainSingle().Which.Roles.Should().Be(Roles.ConCargaMasivaCsv);
    }

    [Fact]
    public void La_query_de_Documentos_abre_el_paso_de_archivo_con_su_contexto()
    {
        var cut = RenderizarAsistenteDocumentos();

        cut.Markup.Should().Contain("Importar documentos");
        cut.Markup.Should().Contain("Ciclo documental");
        cut.FindAll(".paso-importacion-actual").Should().ContainSingle().Which.TextContent.Should().Contain("Analizar");
        cut.FindAll("button").Select(Texto).Should().NotContain("Continuar con Documentos");
        cut.FindAll(".contexto-plantilla-documentos").Should().ContainSingle(
            "la query de la ruta canónica abre directamente el flujo de documentos");
        cut.FindAll(".tarjeta-alcance-documentos").Should().HaveCount(2,
            "la interfaz documental debe ser alcanzable desde la query, sin un parámetro de componente");
    }

    [Fact]
    public void La_query_de_plantilla_Documentos_conserva_el_paso_uno_y_la_preseleccion()
    {
        var cut = RenderizarAsistenteDocumentos(entradaDocumental: false);

        cut.FindAll(".paso-importacion-actual").Should().ContainSingle().Which.TextContent.Should().Contain("Elegir plantilla");
        cut.Find("[role=radiogroup] [data-plantilla='documentos'] [role=radio]")
            .GetAttribute("aria-checked").Should().Be("true");
        cut.FindAll(".contexto-plantilla-documentos").Should().BeEmpty();
    }

    [Fact]
    public void La_query_de_Documentos_no_cambia_el_asistente_integrado_en_Configuracion()
    {
        Services.AddOptions<CaeManager.Infrastructure.Importacion.OpcionesLimitesImportacion>();
        Services.AddSingleton<CaeManager.Infrastructure.Importacion.LimitadorAnalisisImportacion>();
        Services.AddSingleton<CaeManager.Application.Importacion.IPlantillaCaeCompletaConfigurada>(_ => new PlantillaCaeConfiguradaSiempre());
        Services.AddSingleton<ITenantActual>(new TenantEfectivoDePrueba(Guid.NewGuid()));
        Services.AddScoped<IMediator>(_ => new MediadorHistorialVacio());
        Services.AddScoped<ToastService>();
        Services.AddScoped<PuertaAccesoDatos>();
        Services.AddSingleton(PresupuestoMemoria());
        Services.AddLogging();
        JSInterop.Mode = JSRuntimeMode.Loose; // la página monta TituloDePaginaSinPrerender, que importa un módulo JS
        Services.AddLocalization();
        Services.GetRequiredService<NavigationManager>().NavigateTo("importacion?plantilla=documentos&flujo=documentos");

        var cut = Render<PaginaImportacion>(p => p.Add(x => x.IntegradaEnConfiguracion, true));

        cut.FindAll(".paso-importacion-actual").Should().ContainSingle().Which.TextContent.Should().Contain("Elegir plantilla");
        cut.FindAll(".contexto-plantilla-documentos").Should().BeEmpty();
        cut.FindAll(".tarjeta-plantilla-seleccionada").Should().ContainSingle()
            .Which.GetAttribute("data-plantilla").Should().Be("documentos");
    }

    [Fact]
    public void El_alcance_de_Documentos_expone_solo_las_garantias_del_comando()
    {
        var cut = RenderizarAsistenteDocumentos();

        var tarjetas = cut.FindAll(".tarjeta-alcance-documentos");
        tarjetas.Should().HaveCount(2, "el control positivo confirma que el asistente dibujó ambas tarjetas");

        var hace = tarjetas.Single(t => Texto(t.QuerySelector("h3")!) == "Qué hace").QuerySelectorAll("li").Select(Texto);
        hace.Should().HaveCount(3, "el control positivo confirma que se observan las tres promesas");
        hace.Should().Contain("Crea los documentos nuevos de trabajador, con fecha de emisión y vencimiento calculado.");
        hace.Should().Contain("Cruza el DNI con los trabajadores dados de alta y el nombre con el catálogo de tipos.");
        hace.Should().Contain("Deja constancia de cada fila que no entra, con su motivo, en el reporte, y de cuántas fueron en el historial.");

        var noHace = tarjetas.Single(t => Texto(t.QuerySelector("h3")!) == "No hace").QuerySelectorAll("li").Select(Texto);
        noHace.Should().HaveCount(3, "el control positivo confirma que se observan las tres limitaciones");
        noHace.Should().Contain("No da de alta trabajadores ni tipos de documento.");
        noHace.Should().Contain("No adjunta PDF: el archivo se aporta después con subida múltiple.");
        noHace.Should().Contain("No admite fecha de vencimiento: se calcula desde la emisión y la vigencia del tipo.");
    }

    private static string Texto(IElement elemento) => Regex.Replace(elemento.TextContent, @"\s+", " ").Trim();
}

file sealed class PlantillaCaeConfiguradaSiempre : CaeManager.Application.Importacion.IPlantillaCaeCompletaConfigurada
{
    public bool EstaConfigurada => true;
}
