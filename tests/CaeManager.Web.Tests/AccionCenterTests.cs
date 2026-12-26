using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Centros.Queries.ObtenerCentrosParaSelector;
using CaeManager.Application.Comunicaciones.Matching;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionPorId;
using CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadoresParaSelector;
using CaeManager.Application.TiposDocumento.Queries.ObtenerTiposDocumento;
using CaeManager.Web.Features.Comunicaciones.Components;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// Action Center + AI Action Review (Project-Hydra-Negocio/tecnico/docs/COMUNICACIONES.md § 12.6): tarjeta
/// compacta + RevisionSugerenciaModal. El botón principal de la tarjeta
/// siempre abre la revisión — el modal decide solo internamente si hace
/// falta un paso de "campos a revisar" (confianza por campo &lt; 90) antes
/// de la vista previa.
/// </summary>
public class AccionCenterTests : BunitContext
{
    private static readonly CentroSelectorDto CentroA = new(Guid.NewGuid(), "Centro Norte", "Cliente Demo", "Empresa Demo");
    private static readonly TrabajadorSelectorDto TrabajadorA = new(Guid.NewGuid(), "Ana García", null, null);
    private static readonly TipoDocumentoListaDto TipoDocA = new(
        Guid.NewGuid(), "ITA", null, false, 1, CaeManager.Domain.Documentos.AmbitoAplicacion.Trabajador,
        CaeManager.Domain.Documentos.RequisitoDocumental.Si,
        CaeManager.Domain.Documentos.NaturalezaJuridica.RequisitoCliente,
        null, null, null, null, false, false, false, CaeManager.Domain.Documentos.PerfilDocumentoOficial.Ninguno, []);

    /// <summary>RevisionSugerenciaModal pinta sus textos desde TextosSugerenciasIa.</summary>
    public AccionCenterTests()
    {
        Services.AddLocalization();
        // Al elegir Centro, RecordarNombreCentro pregunta por sus nombres alternativos.
        Services.AddSingleton<MediatR.IMediator>(new NombresAlternativosCentroTests.MediadorFalso());
        AddAuthorization().SetAuthorized("persona").SetRoles(CaeManager.Infrastructure.Identity.Roles.GestorCae);
    }

    [Fact]
    public void Sin_ninguna_sugerencia_pendiente_no_renderiza_nada()
    {
        var cut = Render<AccionCenter>();

        cut.FindAll(".accion-center").Should().BeEmpty();
    }

    [Fact]
    public void La_tarjeta_de_visita_muestra_confianza_agregada_y_resumen()
    {
        var sugerencia = new SugerenciaVisitaDetalleDto(
            Guid.NewGuid(), CentroA.Id, CentroA.Nombre, new DateOnly(2026, 8, 20), new DateOnly(2026, 8, 20),
            "Pide una visita el jueves", 92, 95, 95);

        var cut = Render<AccionCenter>(parametros => parametros
            .Add(p => p.SugerenciasVisita, [sugerencia])
            .Add(p => p.CentrosDisponibles, [CentroA]));

        cut.Find(".accion-card-confianza").TextContent.Should().Be("92%");
        cut.Markup.Should().Contain("Pide una visita el jueves");
    }

    [Fact]
    public async Task Descartar_una_sugerencia_de_visita_dispara_el_callback_de_descarte_sin_abrir_el_modal()
    {
        Guid? idDescartado = null;
        var sugerencia = new SugerenciaVisitaDetalleDto(Guid.NewGuid(), null, null, null, null, "Resumen", 80, 0, 0);

        var cut = Render<AccionCenter>(parametros => parametros
            .Add(p => p.SugerenciasVisita, [sugerencia])
            .Add(p => p.OnDescartarSugerenciaVisita, id => idDescartado = id));

        await cut.Find(".accion-card-botones button").ClickAsync();

        idDescartado.Should().NotBeNull();
        cut.FindAll(".revision-stepper").Should().BeEmpty();
    }

    [Fact]
    public async Task Una_visita_con_todos_los_campos_confirmados_abre_el_modal_directo_en_vista_previa()
    {
        var sugerencia = new SugerenciaVisitaDetalleDto(
            Guid.NewGuid(), CentroA.Id, CentroA.Nombre, new DateOnly(2026, 8, 20), new DateOnly(2026, 8, 20),
            "Resumen", 95, 96, 97);

        var cut = Render<AccionCenter>(parametros => parametros
            .Add(p => p.SugerenciasVisita, [sugerencia])
            .Add(p => p.CentrosDisponibles, [CentroA]));

        await cut.FindAll(".accion-card-botones button")[1].ClickAsync();

        cut.Find(".revision-stepper-actual b").TextContent.Should().Be("Vista previa");
        cut.FindAll(".revision-campo-editable").Should().BeEmpty();
    }

    [Fact]
    public async Task Confirmar_una_visita_sin_tocar_nada_manda_los_valores_originales()
    {
        var sugerenciaId = Guid.NewGuid();
        var fecha = new DateOnly(2026, 8, 20);
        (Guid SugerenciaId, Guid? CentroId, DateOnly? FechaInicio, DateOnly? FechaFin)? recibido = null;

        var sugerencia = new SugerenciaVisitaDetalleDto(sugerenciaId, CentroA.Id, CentroA.Nombre, fecha, fecha, "Resumen", 95, 96, 97);

        var cut = Render<AccionCenter>(parametros => parametros
            .Add(p => p.SugerenciasVisita, [sugerencia])
            .Add(p => p.CentrosDisponibles, [CentroA])
            .Add(p => p.OnCrearVisitaDesdeSugerencia, args => recibido = args));

        await cut.FindAll(".accion-card-botones button")[1].ClickAsync(); // abre el modal (paso 2, todo confirmado)
        await cut.Find(".revision-pie-acciones button:last-child").ClickAsync(); // Continuar → paso 3
        await cut.Find(".revision-pie-acciones button:last-child").ClickAsync(); // Ir al formulario de visita

        recibido.Should().Be((sugerenciaId, (Guid?)CentroA.Id, (DateOnly?)fecha, (DateOnly?)fecha));
    }

    [Fact]
    public async Task Un_centro_sin_resolver_abre_el_modal_en_el_paso_de_revision_y_permite_elegirlo()
    {
        var sugerenciaId = Guid.NewGuid();
        (Guid SugerenciaId, Guid? CentroId, DateOnly? FechaInicio, DateOnly? FechaFin)? recibido = null;

        var sugerencia = new SugerenciaVisitaDetalleDto(sugerenciaId, null, null, null, null, "No se identifica el centro", 60, 0, 0);

        var cut = Render<AccionCenter>(parametros => parametros
            .Add(p => p.SugerenciasVisita, [sugerencia])
            .Add(p => p.CentrosDisponibles, [CentroA])
            .Add(p => p.OnCrearVisitaDesdeSugerencia, args => recibido = args));

        await cut.FindAll(".accion-card-botones button")[1].ClickAsync();

        cut.Find(".revision-stepper-actual b").TextContent.Should().Be("Revisar datos");
        // Los textos que atribuyen la lectura al producto llevan su nombre (Marca.Nombre), no una marca escrita a mano.
        cut.Find(".revision-sugerencia-subtitulo").TextContent.Should().Be(
            $"Revisa y corrige únicamente los datos que {Marca.Nombre} no pudo confirmar.");
        cut.Find(".revision-banner").TextContent.Should().Contain(
            $"{Marca.Nombre} no pudo confirmarlos con suficiente confianza");
        cut.Find(".revision-confirmados-toggle").TextContent.Should().Contain($"por {Marca.Nombre}");
        cut.Markup.Should().NotContain("Hydra");
        await cut.Find("select").ChangeAsync(CentroA.Id.ToString());

        // Centro no es obligatorio para Visita (se puede resolver luego en /visitas) — Continuar nunca se bloquea.
        await cut.Find(".revision-pie-acciones button:last-child").ClickAsync(); // Continuar → paso 2
        await cut.Find(".revision-pie-acciones button:last-child").ClickAsync(); // Continuar → paso 3
        await cut.Find(".revision-pie-acciones button:last-child").ClickAsync(); // Ir al formulario de visita

        recibido!.Value.CentroId.Should().Be(CentroA.Id);
    }

    // Ronda 4 de Codex: una fecha a medias llega como «»; sin la marca, «Ir al formulario de visita» navegaba sin la
    // corrección y la Visita se abría con la fecha sugerida, no con la que se estaba escribiendo.
    [Fact]
    public async Task Una_fecha_de_la_visita_a_medias_bloquea_ir_al_formulario_con_aviso_y_la_marca_sobrevive_al_cambio_de_paso()
    {
        (Guid SugerenciaId, Guid? CentroId, DateOnly? FechaInicio, DateOnly? FechaFin)? recibido = null;
        var sugerencia = new SugerenciaVisitaDetalleDto(Guid.NewGuid(), CentroA.Id, CentroA.Nombre, null, null, "Resumen", 60, 95, 0);

        var cut = Render<AccionCenter>(parametros => parametros
            .Add(p => p.SugerenciasVisita, [sugerencia])
            .Add(p => p.CentrosDisponibles, [CentroA])
            .Add(p => p.OnCrearVisitaDesdeSugerencia, args => recibido = args));

        await cut.FindAll(".accion-card-botones button")[1].ClickAsync();
        cut.FindAll("input[data-campo-fecha]").Should().HaveCount(2, "control: las fechas sin confianza se editan en el paso 1");
        await cut.FindAll("input[data-campo-fecha]")[0].InputAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "15/03" });

        await cut.Find(".revision-pie-acciones button:last-child").ClickAsync(); // Continuar → paso 2
        await cut.Find(".revision-pie-acciones button:last-child").ClickAsync(); // Continuar → paso 3
        await cut.Find(".revision-pie-acciones button:last-child").ClickAsync(); // Ir al formulario de visita

        recibido.Should().BeNull("con la fecha a medias no se navega a crear la Visita con la fecha sugerida");
        cut.Find(".revision-banner-error").TextContent.Should().Contain("no es válida");

        await cut.FindAll(".revision-pie button").First(b => b.TextContent.Contains("Volver")).ClickAsync(); // → paso 2
        await cut.FindAll(".revision-pie button").First(b => b.TextContent.Contains("Volver")).ClickAsync(); // → paso 1
        cut.FindAll("input[data-campo-fecha]")[0].GetAttribute("aria-invalid").Should().Be("true",
            "el campo recreado al volver al paso nace con la marca y su aviso");

        await cut.FindAll("input[data-campo-fecha]")[0].InputAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "15/03/2030" });
        await cut.Find(".revision-pie-acciones button:last-child").ClickAsync();
        await cut.Find(".revision-pie-acciones button:last-child").ClickAsync();
        await cut.Find(".revision-pie-acciones button:last-child").ClickAsync();
        recibido!.Value.FechaInicio.Should().Be(new DateOnly(2030, 3, 15), "control positivo: corregida, navega con ella");
    }

    [Fact]
    public async Task Una_sugerencia_de_gestion_con_trabajador_sin_resolver_bloquea_continuar_hasta_elegirlo()
    {
        var sugerencia = new SugerenciaGestionDetalleDto(
            Guid.NewGuid(), null, null, TipoDocA.Id, TipoDocA.Nombre, "Resumen", 70, 0, 95);

        var cut = Render<AccionCenter>(parametros => parametros
            .Add(p => p.SugerenciasGestion, [sugerencia])
            .Add(p => p.TrabajadoresDisponibles, [TrabajadorA])
            .Add(p => p.TiposDocumentoDisponibles, [TipoDocA]));

        await cut.FindAll(".accion-card-botones button")[1].ClickAsync();

        var continuar = cut.Find(".revision-pie-acciones button:last-child");
        continuar.HasAttribute("disabled").Should().BeTrue();

        await cut.Find("select").ChangeAsync(TrabajadorA.Id.ToString());

        continuar = cut.Find(".revision-pie-acciones button:last-child");
        continuar.HasAttribute("disabled").Should().BeFalse();
    }

    [Fact]
    public async Task Los_desplegables_de_la_revision_de_gestion_tienen_nombre_accesible()
    {
        var sugerencia = new SugerenciaGestionDetalleDto(Guid.NewGuid(), null, null, null, null, "Resumen", 70, 0, 0);
        var cut = Render<AccionCenter>(parametros => parametros
            .Add(p => p.SugerenciasGestion, [sugerencia])
            .Add(p => p.TrabajadoresDisponibles, [TrabajadorA])
            .Add(p => p.TiposDocumentoDisponibles, [TipoDocA]));

        await cut.FindAll(".accion-card-botones button")[1].ClickAsync();

        cut.FindAll("select").Select(s => s.GetAttribute("aria-label")).Should().Equal("Trabajador", "Tipo de documento");
    }

    [Fact]
    public async Task El_desplegable_de_centro_de_la_revision_de_visita_tiene_nombre_accesible()
    {
        var sugerencia = new SugerenciaVisitaDetalleDto(Guid.NewGuid(), null, null, null, null, "Resumen", 60, 0, 0);
        var cut = Render<AccionCenter>(parametros => parametros
            .Add(p => p.SugerenciasVisita, [sugerencia])
            .Add(p => p.CentrosDisponibles, [CentroA]));

        await cut.FindAll(".accion-card-botones button")[1].ClickAsync();

        cut.Find("select").GetAttribute("aria-label").Should().Be("Centro");
    }

    [Fact]
    public async Task Confirmar_una_gestion_completa_dispara_generar_gestiones_con_los_ids_finales()
    {
        var sugerenciaId = Guid.NewGuid();
        (Guid SugerenciaId, Guid TrabajadorId, Guid TipoDocumentoId)? recibido = null;

        var sugerencia = new SugerenciaGestionDetalleDto(
            sugerenciaId, TrabajadorA.Id, TrabajadorA.NombreCompleto, TipoDocA.Id, TipoDocA.Nombre, "Resumen", 95, 96, 97);

        var cut = Render<AccionCenter>(parametros => parametros
            .Add(p => p.SugerenciasGestion, [sugerencia])
            .Add(p => p.TrabajadoresDisponibles, [TrabajadorA])
            .Add(p => p.TiposDocumentoDisponibles, [TipoDocA])
            .Add(p => p.OnGenerarGestionesDesdeSugerencia, args => recibido = args));

        await cut.FindAll(".accion-card-botones button")[1].ClickAsync();
        await cut.Find(".revision-pie-acciones button:last-child").ClickAsync(); // Continuar → paso 3
        await cut.Find(".revision-pie-acciones button:last-child").ClickAsync(); // Generar gestiones

        recibido.Should().Be((sugerenciaId, TrabajadorA.Id, TipoDocA.Id));
    }

    [Fact]
    public void Una_confianza_baja_en_la_cabecera_de_tarjeta_lleva_la_clase_de_aviso()
    {
        var sugerencia = new SugerenciaVisitaDetalleDto(Guid.NewGuid(), null, null, null, null, "Resumen", 60, 0, 0);

        var cut = Render<AccionCenter>(parametros => parametros
            .Add(p => p.SugerenciasVisita, [sugerencia]));

        cut.Find(".accion-card-confianza").ClassList.Should().Contain("accion-card-confianza-baja");
    }

    [Fact]
    public async Task Una_sugerencia_de_vinculacion_muestra_el_asunto_destino_y_dispara_el_callback_con_su_id()
    {
        var conversacionDestinoId = Guid.NewGuid();
        var desglose = new DesgloseCoincidenciaDto(40, 0, 0, 0, 0, 0, 10);
        Guid? destinoRecibido = null;

        var cut = Render<AccionCenter>(parametros => parametros
            .Add(p => p.SugerenciaVinculacion, new SugerenciaVinculacionDetalleDto(conversacionDestinoId, "Consulta sobre visita", desglose))
            .Add(p => p.OnVincularConversacion, id => destinoRecibido = id));

        cut.Markup.Should().Contain("Consulta sobre visita");

        await cut.FindAll(".accion-card-botones button")[1].ClickAsync();

        destinoRecibido.Should().Be(conversacionDestinoId);
    }

    [Fact]
    public async Task Descartar_una_sugerencia_de_vinculacion_la_oculta_sin_llamar_al_callback()
    {
        var desglose = new DesgloseCoincidenciaDto(40, 0, 0, 0, 0, 0, 10);
        var vinculado = false;

        var cut = Render<AccionCenter>(parametros => parametros
            .Add(p => p.SugerenciaVinculacion, new SugerenciaVinculacionDetalleDto(Guid.NewGuid(), "Consulta sobre visita", desglose))
            .Add(p => p.OnVincularConversacion, _ => vinculado = true));

        await cut.FindAll(".accion-card-botones button")[0].ClickAsync();

        cut.FindAll(".accion-card").Should().BeEmpty();
        vinculado.Should().BeFalse();
    }
}
