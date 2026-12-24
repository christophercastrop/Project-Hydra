using System.Globalization;
using System.Security.Claims;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ConfiguracionTenant;
using CaeManager.Application.Inbound.ReglasAviso;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Inbound.ReglasAviso;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Layout;
using CaeManager.Web.Features.Inbound.Configuracion;
using CaeManager.Web.Features.Inbound.Configuracion.Components;
using CaeManager.Web.Features.Inbound.Configuracion.Gobierno;
using CaeManager.Web.Features.Inbound.Configuracion.Recursos;
using CaeManager.Web.Features.Inbound.Configuracion.ReglasAviso;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Tests;

/// <summary>
/// Las pantallas de configuración del Tenant TCE de Inbound (pantallas 18 y 20 de la maqueta; «No aplica», la 19, vive ya en la fila del requisito y la prueba PanelRequerimientosContratoTests): rótulos, acciones, estados y
/// estados vacíos. Los datos ficticios viven solo aquí: el adaptador Web de las reglas usa MediatR.
/// </summary>
public class InboundConfiguracionTests : BunitContext
{
    private static readonly Guid TenantConservas = Guid.Parse("00000000-0000-0000-0000-0000000000b1");
    private static readonly Guid TenantPlasticos = Guid.Parse("00000000-0000-0000-0000-0000000000b2");

    private readonly ReglasFalso _reglas = new();
    private readonly GobiernoFalso _gobierno = new();
    private readonly MediadorPorFuncion _mediador;
    private Func<ObtenerConfiguracionInboundQuery, ConfiguracionInboundDto?> _leer = _ => null;
    private Func<CambiarInterruptorCadenaInboundCommand, Result> _cambiar = _ => throw new InvalidOperationException();
    private Func<CambiarRechazoNoVisualizablesCommand, Result> _cambiarRechazo = _ => throw new InvalidOperationException();
    private readonly PermisoGobierno _permiso = new();

    private readonly Seleccion _seleccion = new();

    private sealed class Seleccion : ITenantActual, IAvisoSeleccionRetirada
    {
        public Guid? TenantId { get; private set; } = TenantConservas;
        public event Action<Guid>? TenantSeleccionadoRetirado;

        public void Retirar()
        {
            TenantId = TenantPlasticos;
            TenantSeleccionadoRetirado?.Invoke(TenantConservas);
        }
    }

    private sealed class PermisoGobierno : IAutorizacionInbound
    {
        public Task<bool> Respuesta { get; set; } = Task.FromResult(true);

        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) =>
            capacidad == CapacidadInbound.GobernarInbound ? Respuesta : Task.FromResult(false);
    }

    public InboundConfiguracionTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddScoped<ToastService>();
        Services.AddSingleton<ITenantActual>(_seleccion);
        Services.AddScoped<IServicioReglasAviso, ServicioReglasAvisoConBackend>();
        Services.AddScoped<IServicioGobiernoInbound>(_ => _gobierno);
        _mediador = new MediadorPorFuncion(p => p is CambiarInterruptorCadenaInboundCommand cambio
            ? _cambiar(cambio)
            : p is CambiarRechazoNoVisualizablesCommand rechazo ? _cambiarRechazo(rechazo) : _leer((ObtenerConfiguracionInboundQuery)p));
        Services.AddScoped<ISender>(_ => new EmisorConfiguracion(_reglas, _mediador));
        Services.AddSingleton<IAutorizacionInbound>(_permiso);
        Services.AddScoped<PuertaAccesoDatos>();
        Services.AddScoped<IConfiguracionCadenasInbound, ConfiguracionCadenasInboundConBackend>();
        this.ConRolDeEscritura(Roles.Administrador);
    }

    // CampoTexto retrasa ValorChanged mientras se escribe y lo entrega al perder el foco.
    private static void Escribir<T>(IRenderedComponent<T> cut, string selector, string texto) where T : Microsoft.AspNetCore.Components.IComponent
    {
        // CampoTexto propaga el valor tras una espera o al perder el foco, y su continuación puede correr en otro hilo:
        // sin aguardar a los dos manejadores, la comprobación siguiente compite con el repintado.
        var tecleo = cut.Find(selector).InputAsync(texto);
        cut.Find(selector).BlurAsync().GetAwaiter().GetResult();
        tecleo.GetAwaiter().GetResult();
    }

    private static AngleSharp.Dom.IElement Guardar<T>(IRenderedComponent<T> cut) where T : Microsoft.AspNetCore.Components.IComponent =>
        cut.FindAll("button").Last(b => b.TextContent.Trim() == "Guardar regla");

    // ---------------------------------------------------------------- Reglas de aviso (pantalla 18)

    private static readonly Guid CentroNorte = Guid.NewGuid();
    private static readonly Guid CentroSur = Guid.NewGuid();

    private static ReglaAvisoDto Regla(string nombre, bool serie = false, int dias = 30, bool activa = true, Guid? centro = null)
    {
        var estado = nombre == "Rechazado o pendiente";
        var ajustes = new AjustesReglaAviso(nombre, serie,
            estado ? DisparadorAvisoInbound.EstadoDelRequerimiento : DisparadorAvisoInbound.Vencimiento,
            estado ? 0 : dias, estado ? 3 : 0, estado ? [EstadoParaAvisoInbound.Rechazado] : [], null,
            false, true, true, centro is null, centro is { } id ? [id] : [], "Asunto", "Cuerpo");
        return new(new(Guid.NewGuid(), null, 7), ajustes, activa, false);
    }

    private static ReglasAvisoDto ReglasEjemplo() => new(
        [Regla("Vencimiento a 30 días", serie: true), Regla("Rechazado o pendiente", serie: true),
         Regla("Almacén Huesca: aviso a 15 días", dias: 15, centro: CentroNorte), Regla("Incompleto: recordatorio", activa: false)],
        [new() { Id = CentroNorte, Nombre = "Almacén Huesca", CodigoCentro = "N01", Direccion = "Calle Norte, 1" },
         new() { Id = CentroSur, Nombre = "Almacén Huesca", Direccion = "Calle Sur, 2" }], [], null, true, DocumentoCaducadoActivo: true);

    [Fact]
    public void Sin_acceso_no_se_pintan_reglas_ni_se_pueden_anadir()
    {
        var cut = Render<ReglasAvisoInbound>();
        cut.Markup.Should().Contain("No tienes acceso");
        cut.FindAll("tbody tr").Should().BeEmpty();
        var anadir = cut.FindAll("button").Single(b => b.TextContent.Trim() == "Añadir regla");
        anadir.HasAttribute("disabled").Should().BeTrue();
        anadir.RemoveAttribute("disabled");
        anadir.Click();
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        _reglas.Comandos.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, "Se ha producido un error técnico")]
    [InlineData(false, "Esta organización no tiene una línea vigente de Valida")]
    public void La_carga_distingue_el_fallo_tecnico_de_la_falta_de_linea(bool tecnico, string motivo)
    {
        _reglas.ErrorCarga = tecnico;
        _reglas.SinLinea = !tecnico;
        var cut = Render<ReglasAvisoInbound>();
        cut.Markup.Should().Contain(motivo).And.NotContain("No tienes acceso");
        cut.FindAll("tbody tr").Should().BeEmpty();
    }

    [Fact]
    public void Sin_la_automatizacion_se_explica_el_bloqueo_solo_en_los_vencimientos()
    {
        Services.AddSingleton(new OpcionesAvisosInternosInbound(true));
        _reglas.Datos = ReglasEjemplo() with { DocumentoCaducadoActivo = false };
        var cut = Render<ReglasAvisoInbound>();
        cut.Markup.Should().Contain("Las reglas de vencimiento no generan avisos")
            .And.Contain("Caduca un documento o se acerca su vencimiento");
        var filas = cut.FindAll("tbody tr");
        filas[0].TextContent.Should().Contain("Sin avisos de vencimiento");
        filas[0].QuerySelector("td.col-estado")!.TextContent.Should().Contain("Sin avisos").And.NotContain("Activa");
        filas[1].TextContent.Should().Contain("Activa").And.NotContain("Sin avisos");
        filas[3].TextContent.Should().Contain("Pausada").And.Contain("Sin avisos de vencimiento");
    }

    [Fact]
    public void La_ayuda_explica_las_exclusiones_y_el_correo_semanal()
    {
        _reglas.Datos = ReglasEjemplo();
        var cut = Render<ReglasAvisoInbound>();
        cut.Find(".ra-notas").TextContent.Should().Contain("Empresa contratista").And.Contain("Trabajadores")
            .And.Contain("datos de salud").And.Contain("más de una Participación");
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Añadir regla").Click();
        cut.FindAll("[aria-labelledby=ra-disp] button").Single(b => b.TextContent.Trim() == "Resumen periódico").Click();
        cut.Find("[role=dialog]").TextContent.Should().Contain("recordatorio sin detalles").And.Contain("enlaza al Inicio");
    }

    [Theory]
    [InlineData("es-ES", "el aviso no aparecerá en el Inicio")]
    [InlineData("ca-ES", "l’avís no apareixerà a l’Inici")]
    public void El_editor_advierte_solo_si_se_elige_el_correo_sin_aviso_al_iniciar_sesion(string cultura, string advertencia)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultura);
            _reglas.Datos = ReglasEjemplo() with { Reglas = [Regla("Aviso")] };
            var cut = Render<ReglasAvisoInbound>();
            cut.Find(".ra-acciones button").Click();
            cut.Find("[role=dialog]").TextContent.Should().NotContain(advertencia);
            cut.FindAll("[aria-labelledby=ra-canal] button")[1].Click();
            cut.Find("[role=dialog]").TextContent.Should().Contain(advertencia);
            cut.FindAll("[aria-labelledby=ra-canal] button")[1].Click();
            cut.Find("[role=dialog]").TextContent.Should().NotContain(advertencia);
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Theory]
    [InlineData("es-ES", "(sin asunto)", "(sin cuerpo)")]
    [InlineData("ca-ES", "(sense assumpte)", "(sense cos)")]
    public void La_vista_previa_localiza_el_asunto_y_el_cuerpo_vacios(string cultura, string asunto, string cuerpo)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultura);
            var regla = Regla("Aviso");
            regla = regla with { Ajustes = regla.Ajustes with { Asunto = "", Cuerpo = " " } };
            _reglas.Datos = ReglasEjemplo() with { Reglas = [regla] };
            var cut = Render<ReglasAvisoInbound>();

            cut.Find(".ra-acciones button").Click();

            cut.Find(".ra-correo-a").TextContent.Should().Be(asunto);
            cut.Find(".ra-correo-t").TextContent.Should().Be(cuerpo);
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public async Task Al_actualizar_la_pantalla_se_lee_el_interruptor_actual()
    {
        var valor = "";
        Services.AddSingleton(new OpcionesAvisosInternosInbound(() => valor));
        _reglas.Datos = ReglasEjemplo();
        var cut = Render<ReglasAvisoInbound>();

        cut.WaitForAssertion(() => cut.Find(".ra-subtitulo").TextContent.Should().Contain("todavía no se envían avisos"));
        valor = "true";
        await cut.FindAll("button").First(b => b.TextContent.Contains("Pausadas")).ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => cut.Find(".ra-subtitulo").TextContent.Should().Contain("Los avisos internos están activados")
            .And.NotContain("todavía no se envían avisos"));
    }

    [Fact]
    public void Las_reglas_de_aviso_pintan_rotulos_notas_filas_y_no_dejan_eliminar_las_de_serie()
    {
        _reglas.Datos = ReglasEjemplo();

        var cut = Render<ReglasAvisoInbound>();

        foreach (var rotulo in new[] { "Regla", "Destinatarios", "Cuándo", "Canal", "Ámbito", "Estado", "Añadir", "Todas", "Activas", "Pausadas", "De serie" })
            cut.Markup.Should().Contain(rotulo);
        cut.Markup.Should().Contain("todavía no se envían avisos").And.Contain("Gestores CAE internos de esta organización");
        cut.Markup.Should().Contain("desde el día en que se añade");
        cut.Markup.Should().Contain("30 días antes del vencimiento").And.Contain("Todos los Centros").And.Contain("Almacén Huesca");
        var filas = cut.FindAll("tbody tr");
        filas.Should().HaveCount(4);
        filas.Select(f => f.QuerySelectorAll("button").Any(b => b.TextContent.Trim() == "Eliminar regla")).Should().Equal(false, false, true, true);
        cut.FindAll("[role=switch]").Select(s => s.GetAttribute("aria-checked")).Should().Equal("true", "true", "true", "false");
    }

    [Fact]
    public void Las_reglas_de_aviso_se_filtran_por_texto_y_por_estado_y_enseñan_el_vacio()
    {
        _reglas.Datos = ReglasEjemplo();
        var cut = Render<ReglasAvisoInbound>();

        cut.FindAll("button").First(b => b.TextContent.Contains("Pausadas")).Click();
        cut.FindAll("tbody tr").Should().ContainSingle().Which.TextContent.Should().Contain("Incompleto: recordatorio");

        cut.FindAll("button").First(b => b.TextContent.Contains("Pausadas")).Click();
        Escribir(cut, "input[data-filtro-pantalla]", "zzz");
        cut.Find("[data-pieza=sin-coincidencias]").TextContent.Should().Contain("Ninguna regla coincide con el filtro");
    }

    [Fact]
    public void Dos_filas_con_la_misma_referencia_se_pueden_volver_a_pintar()
    {
        var regla = Regla("Duplicada");
        _reglas.Datos = ReglasEjemplo() with { Reglas = [regla, regla] };
        var cut = Render<ReglasAvisoInbound>();
        Escribir(cut, "input[data-filtro-pantalla]", "Duplicada");
        cut.FindAll("tbody tr").Should().HaveCount(2);
    }

    [Fact]
    public void Sin_reglas_el_vacio_es_distinto_del_filtro_sin_coincidencias()
    {
        _reglas.Datos = ReglasEjemplo() with { Reglas = [] };
        var cut = Render<ReglasAvisoInbound>();
        cut.Find("[data-pieza=sin-reglas]").TextContent.Should().Contain("No hay reglas");
        cut.FindAll("[data-pieza=sin-coincidencias]").Should().BeEmpty();
    }

    [Fact]
    public void El_resumen_de_centros_conserva_la_busqueda_y_el_selector_distingue_los_codigos()
    {
        var regla = Regla("Dos Centros", centro: CentroNorte);
        _reglas.Datos = ReglasEjemplo() with
        {
            Reglas = [regla with { Ajustes = regla.Ajustes with { Centros = [CentroNorte, CentroSur] } }],
            Centros = [new() { Id = CentroNorte, Nombre = "Nave", CodigoCentro = "N01" },
                       new() { Id = CentroSur, Nombre = "Nave", CodigoCentro = "S02" }],
        };
        var cut = Render<ReglasAvisoInbound>();
        cut.Find("tbody").TextContent.Should().Contain("Nave (N01) y 1 más").And.NotContain("S02");
        Escribir(cut, "input[data-filtro-pantalla]", "S02");
        cut.Find(".ra-acciones button").Click();
        cut.FindAll(".ra-centro").Select(b => b.TextContent.Trim()).Should().Equal("✓Nave (N01)", "✓Nave (S02)");
    }

    [Theory]
    [InlineData("N01", "Calle Norte", "Calle Sur", "Nave (N01 · Calle Norte)", "Nave (N01 · Calle Sur)")]
    [InlineData(null, null, null, "Nave · 2", "Nave · 1")]
    [InlineData("N01", "Plaza", "Plaza", "Nave (N01 · Plaza) · 2", "Nave (N01 · Plaza) · 1")]
    public void El_selector_distingue_los_Centros_homonimos_por_direccion_y_en_ultimo_caso_por_orden_de_id(
        string? codigo, string? norte, string? sur, string etiquetaNorte, string etiquetaSur)
    {
        var idNorte = Guid.Parse("00000000-0000-0000-0000-000000000002");
        var idSur = Guid.Parse("00000000-0000-0000-0000-000000000001");
        _reglas.Datos = ReglasEjemplo() with
        {
            Reglas = [Regla("Aviso", centro: idNorte)],
            Centros = [new() { Id = idNorte, Nombre = "Nave", CodigoCentro = codigo, Direccion = norte },
                       new() { Id = idSur, Nombre = "Nave", CodigoCentro = codigo, Direccion = sur }],
        };

        var cut = Render<ReglasAvisoInbound>();
        cut.Find("tbody").TextContent.Should().Contain(etiquetaNorte);
        cut.Find(".ra-acciones button").Click();
        cut.FindAll(".ra-centro").Select(b => b.TextContent.Trim()).Should().Equal($"✓{etiquetaNorte}", etiquetaSur);
    }

    [Fact]
    public async Task Pausar_una_regla_la_cambia_en_el_servicio()
    {
        _reglas.Datos = ReglasEjemplo();
        var cut = Render<ReglasAvisoInbound>();

        cut.Find("[role=switch][aria-label='Pausar la regla Vencimiento a 30 días']").Click();

        await cut.WaitForAssertionAsync(() => cut.Find("[role=switch]").GetAttribute("aria-checked").Should().Be("false"));
        var comando = _reglas.Comandos.Single();
        comando.Accion.Should().Be(AccionReglaAviso.Pausar);
        comando.Referencia!.Revision.Should().Be(7);
    }

    [Fact]
    public async Task El_historial_solicita_el_cursor_y_conserva_los_cambios_anteriores()
    {
        var datos = ReglasEjemplo();
        var cambio = new CambioReglaAvisoDto
        {
            Id = Guid.NewGuid(),
            ReglaId = datos.Reglas[0].Referencia.Id!.Value,
            FechaUtc = DateTime.UnixEpoch.AddDays(1),
            Accion = AccionReglaAviso.Editar,
        };
        var cursor = new CursorAvisos(cambio.FechaUtc, cambio.Id);
        _reglas.Datos = datos with { Historial = [cambio], Siguiente = cursor };
        var cut = Render<ReglasAvisoInbound>();
        _reglas.Datos = datos with { Historial = [cambio with { Id = Guid.NewGuid(), FechaUtc = DateTime.UnixEpoch, Accion = AccionReglaAviso.Crear }] };
        var espera = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _reglas.EsperaPagina = espera;
        // Dos eventos ya enviados al circuito antes de que el navegador deshabilite el botón.
        var clic = cut.FindComponents<Boton>().Single(b => b.Markup.Contains("Ver cambios anteriores", StringComparison.Ordinal))
            .Instance.OnClick;
        var primero = cut.InvokeAsync(() => clic.InvokeAsync());
        await cut.WaitForAssertionAsync(() => _reglas.Paginas.Should().Be(1));
        await cut.InvokeAsync(() => clic.InvokeAsync());
        espera.SetResult();
        await primero;
        _reglas.Paginas.Should().Be(1);

        await cut.WaitForAssertionAsync(() => cut.FindAll(".ra-historial p").Should().HaveCount(2));
        _reglas.Cursor.Should().Be(cursor);
        cut.Find(".ra-historial").TextContent.Should().Contain("Regla creada").And.Contain("Regla modificada");
        cut.FindAll(".ra-historial button").Should().BeEmpty();
    }

    [Fact]
    public async Task Al_retirar_la_seleccion_se_vacian_el_editor_y_la_lista_y_se_descarta_la_pagina_tardia()
    {
        _reglas.Datos = ReglasEjemplo() with { Siguiente = new(DateTime.UnixEpoch, Guid.NewGuid()) };
        var espera = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _reglas.EsperaPagina = espera;
        var cut = Render<ReglasAvisoInbound>();
        cut.Find(".ra-acciones button").Click();
        cut.Find("[role=dialog]").Should().NotBeNull();
        var clic = cut.FindComponents<Boton>().Single(b => b.Markup.Contains("Ver cambios anteriores", StringComparison.Ordinal))
            .Instance.OnClick;
        var pagina = cut.InvokeAsync(() => clic.InvokeAsync());
        await cut.WaitForAssertionAsync(() => _reglas.Paginas.Should().Be(1));
        await cut.InvokeAsync(_seleccion.Retirar);
        cut.FindAll("tbody, [role=dialog]").Should().BeEmpty();
        espera.SetResult();
        await pagina;
        cut.FindAll("tbody, [role=dialog], .ra-historial").Should().BeEmpty();
        Avisos.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Pendiente_de_subir_se_conserva_sin_poder_elegirlo_y_el_correo_explica_el_texto_fijo(bool guardado)
    {
        var regla = Regla("Rechazado o pendiente");
        if (guardado)
            regla = regla with { Ajustes = regla.Ajustes with { Estados = [EstadoParaAvisoInbound.PendienteDeSubir] } };
        _reglas.Datos = ReglasEjemplo() with { Reglas = [regla] };
        var cut = Render<ReglasAvisoInbound>();
        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().ContainSingle());
        cut.Find("button[aria-label='Editar la regla Rechazado o pendiente']").Click();
        cut.WaitForAssertion(() =>
        {
            var opcion = cut.FindAll("[aria-labelledby=ra-est] button").Single(b => b.TextContent.Contains("Pendiente de subir"));
            opcion.HasAttribute("disabled").Should().BeTrue();
            opcion.TextContent.Should().Contain("Todavía no disponible");
            opcion.GetAttribute("aria-pressed").Should().Be(guardado ? "true" : "false");
            cut.Find("[role=dialog]").TextContent.Should().Contain("El correo usa un texto fijo")
                .And.Contain("todavía no se envían");
        });
        Guardar(cut).Click();
        cut.WaitForAssertion(() => _reglas.Comandos.Single().Ajustes!.Estados.Contains(EstadoParaAvisoInbound.PendienteDeSubir)
            .Should().Be(guardado));
    }

    [Fact]
    public void La_empresa_de_una_regla_de_serie_se_muestra_como_pendiente_sin_ofrecerla()
    {
        var serie = Regla("Vencimiento a 30 días", serie: true);
        _reglas.Datos = ReglasEjemplo() with { Reglas = [serie with { Ajustes = serie.Ajustes with { ParaEmpresa = true } }] };
        var cut = Render<ReglasAvisoInbound>();
        cut.Find("button[aria-label='Editar la regla Vencimiento a 30 días']").Click();
        cut.Find("[aria-labelledby=ra-dest]").TextContent.Should().Contain("Destinataria todavía no disponible");
        cut.FindAll("[aria-labelledby=ra-dest] button").Should().BeEmpty();
    }

    [Fact]
    public async Task El_conflicto_conserva_el_editor_y_permite_recargar_la_version_actual()
    {
        _reglas.Datos = ReglasEjemplo();
        _reglas.RechazoAlEscribir = ConfiguracionInboundErrores.Conflicto;
        var cut = Render<ReglasAvisoInbound>();
        cut.Find("button[aria-label='Editar la regla Vencimiento a 30 días']").Click();
        const string selector = "input[aria-label='Días antes del vencimiento']";
        Escribir(cut, selector, "12");
        Guardar(cut).Click();
        await cut.WaitForAssertionAsync(() => cut.Find("[role=dialog]").TextContent.Should().Contain("Otra persona"));
        cut.FindAll("[aria-labelledby=ra-amb] [role=radio]")[1].Click();
        cut.FindAll("[aria-labelledby=ra-amb] [role=radio]")[0].GetAttribute("aria-checked").Should().Be("true");
        await cut.InvokeAsync(() => cut.FindComponent<DrawerFormulario>().Instance.OnGuardar.InvokeAsync());
        _reglas.Comandos.Should().ContainSingle().Which.Ajustes!.DiasUmbral.Should().Be(12);
        _reglas.Datos = ReglasEjemplo() with { Reglas = [Regla("Versión actual")] };
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Recargar reglas").Click();
        cut.Markup.Should().Contain("perderás los cambios sin guardar");
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Seguir editando la regla").Click();
        // CampoTexto conserva el atributo HTML inicial mientras el cambio procede del tecleo.
        var campo = cut.FindComponents<CampoTexto>().Single(c => c.FindAll(selector).Count == 1);
        campo.Instance.Valor.Should().Be("12");
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Recargar reglas").Click();
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Descartar cambios y recargar reglas").Click();
        await cut.WaitForAssertionAsync(() => cut.Find("tbody").TextContent.Should().Contain("Versión actual"));
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        Avisos.Should().BeEmpty();
    }

    [Fact]
    public async Task La_regla_parcial_es_de_solo_lectura_y_el_alta_solo_ofrece_centros_de_la_cartera()
    {
        var propia = Regla("Parcial", centro: CentroNorte) with { SoloLectura = true };
        _reglas.Datos = ReglasEjemplo() with { Reglas = [propia], PuedeElegirTodos = false };
        var cut = Render<ReglasAvisoInbound>();
        var fila = cut.Find("tbody tr");
        fila.TextContent.Should().Contain("Solo lectura. Tu cartera no incluye todos los Centros de Trabajo de esta regla.");
        fila.QuerySelector("[role=switch]")!.HasAttribute("disabled").Should().BeTrue();
        cut.Find("button[aria-label='Ver la regla Parcial']").Click();
        cut.Find("[role=dialog] fieldset.ra-configuracion").HasAttribute("disabled").Should().BeTrue();
        cut.Find("[role=dialog] input[type=text]").GetAttribute("value").Should().Be("Parcial");
        cut.FindAll("[role=dialog] button").Should().NotContain(b => b.TextContent.Trim() == "Guardar regla");
        await cut.InvokeAsync(() => cut.FindComponent<DrawerFormulario>().Instance.OnGuardar.InvokeAsync());
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Cerrar regla").Click();
        _reglas.Comandos.Should().BeEmpty();
        Avisos.Should().BeEmpty();
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Añadir regla").Click();
        var opciones = cut.FindAll("[aria-labelledby=ra-amb] [role=radio]");
        opciones[0].HasAttribute("disabled").Should().BeTrue();
        opciones[1].GetAttribute("aria-checked").Should().Be("true");
        Escribir(cut, "[role=dialog] input[type=text]", "Aviso sin Centro");
        var guardar = Guardar(cut);
        guardar.GetAttribute("title").Should().Contain("Centro de Trabajo");
        guardar.HasAttribute("disabled").Should().BeTrue();
        guardar.RemoveAttribute("disabled");
        guardar.Click();
        _reglas.Comandos.Should().BeEmpty();
        Avisos.Should().BeEmpty();
    }

    [Fact]
    public async Task Mientras_se_guarda_se_ignoran_el_segundo_envio_y_los_cambios_tardios_del_borrador()
    {
        var espera = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _reglas.EsperaGuardado = espera;
        _reglas.Datos = ReglasEjemplo();
        _reglas.RechazoAlEscribir = ErroresReglaAviso.Invalida;
        var cut = Render<ReglasAvisoInbound>();
        cut.Find("button[aria-label='Editar la regla Vencimiento a 30 días']").Click();
        var guardar = cut.FindComponent<DrawerFormulario>().Instance.OnGuardar;
        var primero = cut.InvokeAsync(() => guardar.InvokeAsync());
        await cut.WaitForAssertionAsync(() => _reglas.Comandos.Should().ContainSingle());
        await cut.InvokeAsync(() => guardar.InvokeAsync());
        cut.FindAll("[aria-labelledby=ra-amb] [role=radio]")[1].Click();
        espera.SetResult();
        await primero;

        _reglas.Comandos.Should().ContainSingle();
        cut.FindAll("[aria-labelledby=ra-amb] [role=radio]")[0].GetAttribute("aria-checked").Should().Be("true");
        cut.Find("[role=dialog] .alerta-formulario").TextContent.Should().NotBeNullOrWhiteSpace();
        cut.FindAll("[aria-labelledby=ra-amb] [role=radio]")[1].Click();
        cut.FindAll("[aria-labelledby=ra-amb] [role=radio]")[1].GetAttribute("aria-checked").Should().Be("true");
    }

    [Fact]
    public void La_retirada_no_reescribe_las_entradas_anteriores_del_historial()
    {
        var id = Guid.NewGuid();
        var acciones = new[] { AccionReglaAviso.Retirar, AccionReglaAviso.Reanudar, AccionReglaAviso.Pausar, AccionReglaAviso.Crear };
        _reglas.Datos = ReglasEjemplo() with
        {
            Historial = acciones.Select(a => new CambioReglaAvisoDto
            {
                Id = Guid.NewGuid(),
                ReglaId = id,
                FechaUtc = new DateTime(2026, 7, 1, 23, 15, 0, DateTimeKind.Utc),
                NombreRetirada = "Aviso retirado",
                Accion = a,
            }).ToList(),
        };
        var cut = Render<ReglasAvisoInbound>();
        var entradas = cut.FindAll(".ra-historial p");
        entradas.Should().OnlyContain(p => p.TextContent.StartsWith("02/07/2026 01:15", StringComparison.Ordinal)
            && p.TextContent.EndsWith("Aviso retirado", StringComparison.Ordinal));
        entradas.Select(p => p.TextContent.Split('·')[1].Trim())
            .Should().Equal("Regla eliminada", "Regla reanudada", "Regla pausada", "Regla creada");
    }

    [Theory]
    [InlineData("es", "7 días antes del vencimiento y cada 2 días hasta que vence", "El día que vence",
        "Resumen semanal los viernes", "Una vez por rechazo en la revisión diaria (Rechazado, Incompleto)",
        "Selecciona al menos un canal.", "Montajes Moncayo S.L. Planta Zaragoza Norte {desconocida}")]
    [InlineData("ca-ES", "7 dies abans del venciment i cada 2 dies fins que venç", "El dia que venç",
        "Resum setmanal els divendres", "Un cop per rebuig a la revisió diària (Rebutjat, Incomplet)",
        "Selecciona almenys un canal.", "Muntatges Moncayo S.L. Planta Saragossa Nord {desconocida}")]
    public void La_logica_de_las_reglas_describe_cuando_avisa_pide_canal_y_conserva_variables_desconocidas(
        string idioma, string hastaVencer, string alVencer, string semanal, string unaVez, string faltaCanal, string ejemplo)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(idioma);
            var logica = new LogicaReglasAviso(Services.GetRequiredService<IStringLocalizer<TextosReglasAviso>>());
            var regla = Regla("Aviso", dias: 7);
            var ajustes = regla.Ajustes;
            logica.Cuando(ajustes with { RepetirCadaDias = 2 }).Should().Be(hastaVencer);
            logica.Cuando(ajustes with { DiasUmbral = 0 }).Should().Be(alVencer);
            logica.Cuando(ajustes with
            {
                Disparador = DisparadorAvisoInbound.ResumenPeriodico,
                DiasUmbral = 0,
                DiaResumen = DayOfWeek.Friday,
            }).Should().Be(semanal);
            logica.Cuando(ajustes with
            {
                DeSerie = true,
                Disparador = DisparadorAvisoInbound.EstadoDelRequerimiento,
                DiasUmbral = 0,
                Estados = [EstadoParaAvisoInbound.Rechazado, EstadoParaAvisoInbound.Incompleto],
            }).Should().Be(unaVez);

            logica.Cuando(ajustes with { Disparador = DisparadorAvisoInbound.DocumentoNuevo })
                .Should().Contain(idioma == "es" ? "revisión diaria" : "revisió diària");
            var borrador = BorradorRegla.De(regla);
            borrador.PorCorreo = false;
            borrador.AlIniciarSesion = false;
            logica.Motivo(borrador).Should().Be(faltaCanal);
            logica.Sustituir("{Empresa contratista} {Centro} {desconocida}").Should().Be(ejemplo);
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Theory]
    [InlineData("es", "Resumen semanal", "Vencimiento a 30 días", "Rechazo en la revisión diaria")]
    [InlineData("ca-ES", "Resum setmanal", "Venciment a 30 dies", "Rebuig a la revisió diària")]
    public async Task El_nombre_de_serie_se_traduce_sin_cambiar_la_clave_ni_el_nombre_guardado(
        string idioma, string resumen, string vencimiento, string rechazo)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(idioma);
            var datos = new DatosReglasAviso();
            Services.AddScoped<ISender>(_ => datos);
            var cut = Render<ReglasAvisoInbound>();
            cut.WaitForAssertion(() => cut.FindAll(".ra-nombre").Select(e => e.TextContent).Should().Equal(
                resumen, vencimiento, vencimiento.Replace("30", "15"), vencimiento.Replace("30", "7"), rechazo));
            cut.FindAll("tbody tr")[1].QuerySelector(".ra-acciones button")!.Click();
            cut.Find("[role=dialog] input[type=text]").GetAttribute("value").Should().Be(vencimiento);
            Escribir(cut, "[role=dialog] input[type=number]", "20");
            await cut.InvokeAsync(() => cut.FindComponent<DrawerFormulario>().Instance.OnGuardar.InvokeAsync());
            var guardada = datos.Filas.Single();
            guardada.Nombre.Should().Be("Vencimiento a 30 días");
            guardada.DiasUmbral.Should().Be(20);
            cut.Find($"tr[data-regla='{guardada.Id}'] .ra-nombre").TextContent.Should().Be(vencimiento);
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Theory]
    [InlineData("es", "Editar la regla General", "Guardar regla",
        "Necesitas ver todos los Centros de Trabajo a los que se aplica la regla.")]
    [InlineData("ca-ES", "Edita la regla General", "Desa la regla",
        "Cal que puguis veure tots els Centres de Treball als quals s’aplica la regla.")]
    public async Task Al_limitar_una_regla_el_servidor_revisa_incluso_los_centros_sin_vinculo(
        string idioma, string editar, string guardar, string rechazo)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(idioma);
            var datos = new DatosReglasAviso { Cartera = new AlcanceDatosServiceFalso(false, centroIdsParaGestion: [CentroNorte]) };
            datos.Catalogo.Add(new() { Id = CentroNorte, Nombre = "Norte" });
            var regla = ReglaAvisoTenantInbound.Propia("General", PautaAvisoInbound.Vencimiento(10), DiaDeNegocio.Hoy(), true);
            datos.Agregar(regla);
            Services.AddScoped<ISender>(_ => datos);
            var cut = Render<ReglasAvisoInbound>();
            cut.Find($"button[aria-label='{editar}']").Click();
            cut.FindAll("[aria-labelledby=ra-amb] [role=radio]")[1].Click();
            cut.Find(".ra-centro").Click();

            // La selección cubría todo el catálogo al abrir el editor. Al guardar ya no lo cubre.
            datos.Catalogo.Add(new() { Id = CentroSur, Nombre = "Centro reservado" });
            cut.FindAll("button").Last(b => b.TextContent.Trim() == guardar).Click();

            await cut.WaitForAssertionAsync(() => cut.Find("[role=dialog] .alerta-formulario").TextContent.Should().Be(rechazo));
            cut.Markup.Should().NotContain("Centro reservado").And.NotContain(CentroSur.ToString());
            datos.Guardados.Should().Be(0);
            regla.TodosLosCentros.Should().BeTrue();

            datos.Cartera = new AlcanceDatosServiceFalso(false, centroIdsParaGestion: [CentroNorte, CentroSur]);
            cut.FindAll("button").Last(b => b.TextContent.Trim() == guardar).Click();
            await cut.WaitForAssertionAsync(() => datos.Guardados.Should().Be(1));
            regla.Centros.Select(c => c.CentroId).Should().Equal(CentroNorte);
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public void El_editor_rechaza_nombres_con_controles_o_mas_de_200_caracteres_unicode()
    {
        _reglas.Datos = ReglasEjemplo();
        var cut = Render<ReglasAvisoInbound>();
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Añadir regla").Click();
        const string campo = "[role=dialog] input[type=text]";
        var limite = new string('a', 199) + "\U0001F4C5";
        foreach (var nombre in new[] { limite + "a", "Aviso\thoy" })
        {
            Escribir(cut, campo, nombre);
            cut.WaitForAssertion(() =>
            {
                Guardar(cut).HasAttribute("disabled").Should().BeTrue();
                Guardar(cut).GetAttribute("title").Should().Contain("200 caracteres").And.Contain("caracteres de control");
            }, TimeSpan.FromSeconds(10));
        }
        Escribir(cut, campo, limite);
        cut.WaitForAssertion(() => Guardar(cut).HasAttribute("disabled").Should().BeFalse(), TimeSpan.FromSeconds(10));
        _reglas.Comandos.Should().BeEmpty();
    }

    [Fact]
    public async Task Añadir_una_regla_pide_lo_que_falta_enseña_la_vista_previa_y_guarda()
    {
        _reglas.Datos = ReglasEjemplo();
        var cut = Render<ReglasAvisoInbound>();

        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Añadir regla").Click();

        cut.Markup.Should().Contain("Añadir regla de aviso").And.Contain("Regla propia de esta organización");
        cut.Find("[data-pieza=vista-previa]").TextContent.Should().Contain("Póliza de responsabilidad civil").And.NotContain("{requerimiento}");
        cut.FindAll("[role=dialog] button.ra-opcion").Should().NotContain(b => b.TextContent.Contains("Empresa contratista"));
        Guardar(cut).GetAttribute("title").Should().Contain("nombre");
        cut.FindAll("[role=radio]").Single(b => b.TextContent.Trim() == "Solo algunos Centros de Trabajo").Click();
        Escribir(cut, "[role=dialog] input[type=text]", "Aviso a 20 días");
        Guardar(cut).HasAttribute("disabled").Should().BeTrue();
        cut.FindAll("[role=radio]").Should().OnlyContain(b => !b.HasAttribute("aria-pressed"));
        cut.FindAll(".ra-centro").Select(b => b.TextContent.Trim()).Should().Equal("Almacén Huesca (N01)", "Almacén Huesca (Calle Sur, 2)");
        cut.FindAll(".ra-centro")[1].Click();
        cut.FindAll(".ra-centro").Select(b => b.GetAttribute("aria-pressed")).Should().Equal("false", "true");
        cut.Find("[aria-labelledby=ra-canal] button").Click();
        cut.FindAll("[aria-labelledby=ra-canal] button").Select(b => b.GetAttribute("aria-pressed")).Should().Equal("false", "true");
        cut.FindAll(".ra-previa button").Select(b => b.GetAttribute("aria-pressed")).Should().Equal("true", "false");
        cut.FindAll(".ra-previa button")[1].Click();
        cut.FindAll(".ra-previa button").Select(b => b.GetAttribute("aria-pressed")).Should().Equal("false", "true");
        Guardar(cut).HasAttribute("disabled").Should().BeFalse();
        Guardar(cut).Click();

        await cut.WaitForAssertionAsync(() => cut.Find("tbody").TextContent.Should().Contain("Aviso a 20 días"));
        var comando = _reglas.Comandos.Single();
        comando.Accion.Should().Be(AccionReglaAviso.Crear);
        comando.Ajustes!.Centros.Should().Equal(CentroSur);
        comando.Ajustes.DeSerie.Should().BeFalse();
        comando.Ajustes.ParaEmpresa.Should().BeFalse();
    }

    [Theory]
    [InlineData("Vencimiento a 30 días", "Días antes del vencimiento", 5, 0)]
    [InlineData("Vencimiento a 30 días", "Repetir cada cuántos días", 30, 5)]
    [InlineData("Rechazado o pendiente", "Repetir cada cuántos días", 0, 5)]
    public async Task Los_campos_de_dias_conservan_el_cero_inicial_al_teclear_y_guardan_el_entero(
        string regla, string etiqueta, int dias, int repeticion)
    {
        _reglas.Datos = ReglasEjemplo();
        var cut = Render<ReglasAvisoInbound>();
        cut.Find($"button[aria-label='Editar la regla {regla}']").Click();
        var selector = $"input[aria-label='{etiqueta}']";

        await cut.Find(selector).InputAsync("05");

        var campo = cut.FindComponents<CampoTexto>().Single(c => c.FindAll(selector).Count == 1);
        campo.Instance.Valor.Should().Be("05", "si el editor devuelve «5» antes de perder el foco, CampoTexto recrea el input");
        Guardar(cut).Click();
        await cut.WaitForAssertionAsync(() => _reglas.Comandos.Should().ContainSingle());
        var guardada = _reglas.Comandos.Single().Ajustes!;
        guardada.DiasUmbral.Should().Be(dias);
        guardada.RepetirCadaDias.Should().Be(repeticion);
    }

    // ---------------------------------------------------------------- Gobierno de Inbound (pantalla 20)

    private static GobiernoInbound GobiernoEjemplo(bool activa = true) => new(
        "Logística Delta Sur S.A.", "Gestiones CAE Ebro S.L.", "Vigente", new DateOnly(2026, 3, 1), new DateOnly(2027, 2, 28),
        ["Conservas Moncayo Norte S.A.", "Plásticos Jalón S.A."],
        new ConvalidacionConfigurada(activa, [TenantConservas], ["trabajador/aptitud"]),
        [new TenantTceConvalidable(TenantConservas, "Conservas Moncayo Norte S.A.", "Gestionado por Gestiones CAE Ebro S.L."),
         new TenantTceConvalidable(TenantPlasticos, "Plásticos Jalón S.A.", "Gestionado por Gestiones CAE Ebro S.L.")],
        [new TipoRequisitoConvalidable("trabajador/aptitud", "Aptitud médica", "Trabajador"), new TipoRequisitoConvalidable("trabajador/epi", "Entrega de EPI", "Trabajador"),
         new TipoRequisitoConvalidable("empresa/poliza", "Póliza de responsabilidad civil", "Empresa"),
         new TipoRequisitoConvalidable("vehiculo/seguro", "Seguro", "Vehículo"), new TipoRequisitoConvalidable("empresa/seguro", "Seguro", "Empresa")],
        [new CambioGobierno(new DateTime(2026, 11, 2, 10, 5, 0), "Elena Gracia Sanz", "Activó la convalidación entre Tenants TCE con Conservas Moncayo Norte S.A. y 1 tipo de requisito.")]);

    private static readonly Guid Autor = Guid.Parse("aabbccdd-1234-4321-8765-123456abcdef");
    private static readonly DateTime Instante = new(2026, 11, 2, 10, 5, 0, DateTimeKind.Utc);

    private static ConfiguracionInboundDto Lectura(ConfiguracionInboundTenant configuracion, int? antesDeVersion = null) =>
        new(configuracion.NumeroVersion, configuracion.NumeroVersion == 0,
            [.. Enum.GetValues<CadenaInbound>().Select(c =>
                new InterruptorCadenaInboundDto(c, CambioConfiguracionInbound.CodigoDe(c), configuracion.ModoDe(c)))],
            configuracion.AltaPorCif,
            [.. configuracion.Historial.Reverse()
                .Where(c => antesDeVersion is null || c.VersionNueva < antesDeVersion)
                .Take(ObtenerConfiguracionInboundQuery.MaximoCambiosHistorial)
                .Select(c => new CambioConfiguracionInboundDto(c.VersionAnterior, c.VersionNueva, c.Ajuste,
                    c.ValorAnterior, c.ValorNuevo, c.CambiadoPorUsuarioId, c.CambiadoEnUtc))])
        {
            RechazarAutomaticamenteDocumentosNoVisualizables = configuracion.RechazarAutomaticamenteDocumentosNoVisualizables,
        };

    private const string Rechazo = "[data-pieza=rechazo-no-visualizables]";

    private IRenderedComponent<GobiernoDeInbound> ConRechazo(ConfiguracionInboundTenant configuracion)
    {
        _cambiarRechazo = cambio =>
        {
            configuracion.CambiarRechazoNoVisualizables(cambio.Rechazar, Autor, Instante);
            return Result.Exito();
        };
        return ConCadenas(configuracion);
    }

    [Theory]
    [InlineData("es-ES", "Rechazar automáticamente los documentos que no se pueden mostrar",
        "Si un archivo está dañado, tiene contraseña o su formato no se admite, se rechaza solo y se explica el motivo a quien lo subió. Si está apagado, queda sin validar hasta que alguien lo revise.",
        "Desactivado", "Activado")]
    [InlineData("ca-ES", "Rebutja automàticament els documents que no es poden mostrar",
        "Si un fitxer està malmès, té contrasenya o el seu format no s’admet, es rebutja sol i s’explica el motiu a qui l’ha pujat. Si està desactivat, queda sense validar fins que algú el revisi.",
        "Desactivat", "Activat")]
    public void El_rechazo_de_no_visualizables_nace_apagado_y_cada_pulsacion_lo_guarda_con_la_version_vista(
        string cultura, string rotulo, string ayuda, string desactivado, string activado)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultura);
            var cut = ConRechazo(ConfiguracionInboundTenant.PorOmision());
            cut.Find($"{Rechazo} h2").TextContent.Should().Be(rotulo);
            cut.Find($"{Rechazo} p").TextContent.Should().Be(ayuda);
            var interruptor = cut.Find($"{Rechazo} [role=switch]");
            interruptor.GetAttribute("aria-checked").Should().Be("false");
            interruptor.GetAttribute("aria-labelledby").Should().Be(cut.Find($"{Rechazo} h2").Id);
            interruptor.GetAttribute("aria-describedby").Should().Be(cut.Find($"{Rechazo} p").Id);

            interruptor.Click();
            cut.Find($"{Rechazo} [role=switch]").GetAttribute("aria-checked").Should().Be("true");
            cut.FindAll("[data-pieza=historial-cadenas] tbody tr")[0].Children.Skip(2).Select(c => c.TextContent)
                .Should().Equal(rotulo, desactivado, activado);

            cut.Find($"{Rechazo} [role=switch]").Click();
            cut.Find($"{Rechazo} [role=switch]").GetAttribute("aria-checked").Should().Be("false");
            _mediador.Enviadas.OfType<CambiarRechazoNoVisualizablesCommand>().Should().Equal(
                new CambiarRechazoNoVisualizablesCommand(true, 0), new CambiarRechazoNoVisualizablesCommand(false, 1));
            _mediador.Enviadas.OfType<CambiarInterruptorCadenaInboundCommand>().Should().BeEmpty();
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Theory]
    [InlineData(false, "Desactivado")]
    [InlineData(true, "Activado")]
    public void Sin_capacidad_de_gobierno_el_rechazo_de_no_visualizables_se_lee_sin_interruptor(bool activo, string estado)
    {
        _permiso.Respuesta = Task.FromResult(false);
        var configuracion = ConfiguracionInboundTenant.PorOmision();
        configuracion.CambiarRechazoNoVisualizables(activo, Autor, Instante);

        var cut = ConRechazo(configuracion);

        cut.Find($"{Rechazo} .gb-b").TextContent.Should().Be(estado);
        cut.FindAll($"{Rechazo} button").Should().BeEmpty();
    }

    [Fact]
    public void El_conflicto_del_rechazo_de_no_visualizables_ensena_el_valor_guardado_y_no_reintenta()
    {
        var configuracion = ConfiguracionInboundTenant.PorOmision();
        var cut = ConRechazo(configuracion);
        _cambiarRechazo = _ =>
        {
            configuracion.CambiarModo(CadenaInbound.CierreDelDia, ModoCadena.Activa, Autor, Instante);
            return Result.Fallo(ConfiguracionInboundErrores.Conflicto);
        };

        cut.Find($"{Rechazo} [role=switch]").Click();

        cut.Find(Rechazo).TextContent.Should().Contain("Otra persona ha cambiado la configuración");
        cut.Find($"{Rechazo} [role=switch]").GetAttribute("aria-checked").Should().Be("false");
        cut.Find("[data-pieza=cadenas]").TextContent.Should().Contain("Versión 1.").And.NotContain("Otra persona");
        _mediador.Enviadas.OfType<CambiarRechazoNoVisualizablesCommand>().Should().ContainSingle();
    }

    [Fact]
    public void La_denegacion_del_rechazo_de_no_visualizables_retira_las_acciones()
    {
        var cut = ConRechazo(ConfiguracionInboundTenant.PorOmision());
        _cambiarRechazo = _ => Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        cut.Find($"{Rechazo} [role=switch]").Click();

        cut.Find(Rechazo).TextContent.Should().Contain("revise tu acceso").And.Contain("Desactivado");
        cut.FindAll($"{Rechazo} button, [data-pieza=cadenas] button").Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, "No se recibió la respuesta. Revisa el valor actual")]
    [InlineData(false, "No se pudo guardar el ajuste.")]
    public void Un_fallo_al_guardar_el_rechazo_de_no_visualizables_avisa_y_recarga(bool sinRespuesta, string aviso)
    {
        var cut = ConRechazo(ConfiguracionInboundTenant.PorOmision());
        _cambiarRechazo = _ => sinRespuesta
            ? throw new TimeoutException() : Result.Fallo(Error.Crear("ConfiguracionInbound.Invalida", "Detalle interno"));

        cut.Find($"{Rechazo} [role=switch]").Click();

        cut.Find(Rechazo).TextContent.Should().Contain(aviso).And.NotContain("Detalle interno");
        _mediador.Enviadas.OfType<ObtenerConfiguracionInboundQuery>().Should().HaveCount(2);
        _mediador.Enviadas.OfType<CambiarRechazoNoVisualizablesCommand>().Should().ContainSingle();
    }

    [Fact]
    public void Si_falla_la_recarga_tras_cambiar_el_rechazo_de_no_visualizables_el_interruptor_queda_bloqueado()
    {
        var cut = ConRechazo(ConfiguracionInboundTenant.PorOmision());
        _leer = _ => throw new TimeoutException();

        cut.Find($"{Rechazo} [role=switch]").Click();

        cut.Find(Rechazo).TextContent.Should().Contain("No se pudo comprobar el valor actual");
        cut.Find($"{Rechazo} [role=switch]").HasAttribute("disabled").Should().BeTrue();
    }

    [Fact]
    public void Mientras_se_edita_una_automatizacion_no_se_cambia_el_rechazo_de_no_visualizables()
    {
        var cut = ConRechazo(ConfiguracionInboundTenant.PorOmision());
        ElegirModo(cut, CadenaInbound.DocumentoCaducado, ModoCadena.Activa);

        var interruptor = cut.Find($"{Rechazo} [role=switch]");
        interruptor.HasAttribute("disabled").Should().BeTrue();
        interruptor.RemoveAttribute("disabled");
        interruptor.Click();

        _mediador.Enviadas.OfType<CambiarRechazoNoVisualizablesCommand>().Should().BeEmpty();
    }

    [Fact]
    public void Sin_fila_se_consultan_diez_automatizaciones_apagadas_sin_crear_configuracion()
    {
        _leer = _ => Lectura(ConfiguracionInboundTenant.PorOmision());

        var cut = Render<GobiernoDeInbound>();

        cut.Find("[data-pieza=cadenas]").TextContent.Should().Contain("Versión 0.").And.Contain("valores predeterminados")
            .And.Contain("El registro automático de vencimientos está apagado. La comprobación de requisitos sigue funcionando.");
        cut.FindAll("[data-pieza=cadenas] tbody tr").Should().HaveCount(10);
        cut.FindAll("[data-pieza=cadenas] tbody td:nth-child(2)").Select(c => c.TextContent.Trim())
            .Should().Equal(Enumerable.Repeat("Apagada", 10));
        cut.Find("[data-pieza=historial-cadenas]").TextContent.Should().Contain("Todavía no se ha cambiado ningún ajuste.");
        _mediador.Enviadas.Should().ContainSingle().Which.Should().BeOfType<ObtenerConfiguracionInboundQuery>();
    }

    [Fact]
    public void El_modo_guardado_no_promete_reacciones_y_el_historial_muestra_los_valores_sin_identificar_al_autor()
    {
        var configuracion = ConfiguracionInboundTenant.PorOmision();
        configuracion.CambiarModo(CadenaInbound.DocumentoCaducado, ModoCadena.SoloProponer, Autor, Instante);
        configuracion.CambiarModo(CadenaInbound.ContratoFinalizado, ModoCadena.Activa, Autor, Instante);
        configuracion.CambiarAltaPorCif(ModoAltaPorCif.Automatica, Autor, Instante);
        _leer = _ => Lectura(configuracion);

        var cut = Render<GobiernoDeInbound>();

        cut.Find("[data-pieza=cadenas]").TextContent.Should().Contain("Versión 3.").And.Contain("ajustes guardados");
        var filas = cut.FindAll("[data-pieza=cadenas] tbody tr");
        filas[0].TextContent.Should().Contain("Solo proponer").And.Contain("Se registran vencimientos de algunos documentos. No se envían avisos.");
        filas[1].TextContent.Should().Contain("Finaliza un contrato de acceso").And.Contain("Activa");
        filas.Skip(1).Should().HaveCount(9).And.OnlyContain(f => f.TextContent.Contains("Esta automatización aún no está disponible."));
        var historial = cut.FindAll("[data-pieza=historial-cadenas] tbody tr");
        historial.Select(f => f.Children[0].TextContent).Should().Equal("3", "2", "1");
        historial[0].TextContent.Should().Contain("relaciones empresariales").And.Contain("Con aceptación previa").And.Contain("Automática");
        historial[1].Children.Select(c => c.TextContent.Trim()).Should()
            .Equal("2", "02/11/2026 11:05", "Finaliza un contrato de acceso", "Apagada", "Activa");
        historial[2].TextContent.Should().Contain("Solo proponer");
        cut.Markup.Should().NotContain(Autor.ToString()).And.NotContain("C-1").And.NotContain("SoloProponer").And.NotContain("AltaPorCif");
    }

    [Fact]
    public void Sin_capacidad_de_gobierno_la_lectura_disponible_no_ofrece_acciones()
    {
        _permiso.Respuesta = Task.FromResult(false);
        _leer = _ => Lectura(ConfiguracionInboundTenant.PorOmision());

        var cut = Render<GobiernoDeInbound>();

        cut.Find("[data-pieza=cadenas]").TextContent.Should().Contain("Solo lectura");
        cut.Find(".contenedor-pagina").TextContent.Should().Contain("La convalidación entre organizaciones aún no está disponible.")
            .And.NotContain("Estos ajustes no están disponibles").And.NotContain("Conservas Moncayo");
        cut.FindAll("[data-pieza=quien-gestiona], [data-pieza=convalidacion], [data-pieza=aviso-vista-previa], [role=switch], button:not([data-abrir-atajos]), input, select")
            .Should().BeEmpty();
    }

    private IRenderedComponent<GobiernoDeInbound> ConCadenas(ConfiguracionInboundTenant configuracion)
    {
        _leer = q => Lectura(configuracion, q.AntesDeVersion);
        _cambiar = cambio =>
        {
            configuracion.CambiarModo(cambio.Cadena, cambio.Modo, Autor, Instante);
            return Result.Exito();
        };
        return Render<GobiernoDeInbound>();
    }

    private static AngleSharp.Dom.IElement ElegirModo(IRenderedComponent<GobiernoDeInbound> cut, CadenaInbound cadena, ModoCadena modo)
    {
        var fila = $"[data-pieza=cadenas] tbody tr:nth-child({(int)cadena})";
        cut.Find($"{fila} button").Click();
        cut.Find($"{fila} select").Change(modo.ToString());
        return cut.Find($"{fila} button");
    }

    [Fact]
    public void Las_diez_cadenas_envian_los_tres_modos_con_la_version_vista_y_actualizan_el_historial()
    {
        var cut = ConCadenas(ConfiguracionInboundTenant.PorOmision());
        var version = 0;
        foreach (var cadena in Enum.GetValues<CadenaInbound>())
        {
            foreach (var modo in new[] { ModoCadena.SoloProponer, ModoCadena.Activa, ModoCadena.Apagada })
            {
                var boton = ElegirModo(cut, cadena, modo);
                boton.TextContent.Trim().Should().Be(modo == ModoCadena.Apagada ? "Apagar automatización" : "Guardar modo");
                _mediador.Enviadas.OfType<CambiarInterruptorCadenaInboundCommand>().Should().HaveCount(version);
                boton.Click();

                _mediador.Enviadas.OfType<CambiarInterruptorCadenaInboundCommand>().Last()
                    .Should().Be(new CambiarInterruptorCadenaInboundCommand(cadena, modo, version));
                version++;
                var historial = cut.FindAll("[data-pieza=historial-cadenas] tbody tr");
                historial.Should().HaveCount(version);
                var fila = cut.FindAll("[data-pieza=cadenas] tbody tr")[(int)cadena - 1];
                historial[0].Children[2].TextContent.Should().Be(fila.Children[0].TextContent);
                historial[0].Children[4].TextContent.Should().Be(fila.Children[1].TextContent.Trim());
            }
        }
        _gobierno.Guardadas.Should().BeEmpty();
    }

    [Fact]
    public void Guardar_desde_una_pagina_anterior_vuelve_al_cambio_reciente()
    {
        var cut = ConCadenas(ConCambios(101));
        cut.Find("[data-pieza=historial-cadenas] button").Click();

        ElegirModo(cut, CadenaInbound.DocumentoCaducado, ModoCadena.Activa).Click();

        _mediador.Enviadas.OfType<CambiarInterruptorCadenaInboundCommand>().Single().VersionEsperada.Should().Be(101);
        cut.Find("[data-pieza=historial-cadenas] tbody td").TextContent.Should().Be("102");
        cut.Find("[data-pieza=historial-cadenas] button").TextContent.Trim().Should().Be("Ver cambios anteriores");
    }

    [Fact]
    public async Task Volver_al_mismo_modo_no_envia_comando_ni_deja_registro_aunque_se_invoque_el_boton()
    {
        var cut = ConCadenas(ConCambios(1));
        ElegirModo(cut, CadenaInbound.CierreDelDia, ModoCadena.SoloProponer);
        cut.Find("[data-pieza=cadenas] select").Change(nameof(ModoCadena.Activa));
        var guardar = cut.FindComponents<Boton>().Single(b => b.Markup.Contains("Guardar modo", StringComparison.Ordinal));
        guardar.Instance.Deshabilitado.Should().BeTrue();

        await cut.InvokeAsync(() => guardar.Instance.OnClick.InvokeAsync());

        _mediador.Enviadas.Should().ContainSingle();
        cut.FindAll("[data-pieza=historial-cadenas] tbody tr").Should().ContainSingle();
    }

    [Fact]
    public void El_conflicto_muestra_el_modo_que_gano_en_la_misma_fila_y_no_reintenta()
    {
        var configuracion = ConfiguracionInboundTenant.PorOmision();
        var cut = ConCadenas(configuracion);
        _cambiar = cambio =>
        {
            configuracion.CambiarModo(cambio.Cadena, ModoCadena.SoloProponer, Autor, Instante);
            return Result.Fallo(ConfiguracionInboundErrores.Conflicto);
        };

        ElegirModo(cut, CadenaInbound.ContratoFinalizado, ModoCadena.Activa).Click();

        cut.Find("[data-pieza=cadenas] tbody tr:nth-child(2) td:nth-child(2)").TextContent.Should()
            .Contain("Otra persona").And.Contain("Solo proponer").And.Contain("«Activa»");
        cut.Find("[data-pieza=cadenas]").TextContent.Should().Contain("Versión 1.");
        cut.FindAll("[data-pieza=cadenas] select").Should().BeEmpty();
        _mediador.Enviadas.OfType<CambiarInterruptorCadenaInboundCommand>().Should().ContainSingle();
    }

    [Theory]
    [InlineData(false, "revise tu acceso")]
    [InlineData(true, "Valida no está vigente")]
    public void La_denegacion_al_guardar_retira_las_acciones_y_conserva_la_lectura(bool sinLineaInbound, string aviso)
    {
        var cut = ConCadenas(ConfiguracionInboundTenant.PorOmision());
        _cambiar = _ => Result.Fallo(sinLineaInbound ? ConfiguracionInboundErrores.SinLineaInbound : AutorizacionInboundErrores.SinCapacidad);

        ElegirModo(cut, CadenaInbound.DocumentoCaducado, ModoCadena.Activa).Click();

        cut.Find("[data-pieza=cadenas]").TextContent.Should().Contain("Solo lectura").And.Contain(aviso);
        cut.FindAll("[data-pieza=cadenas] button, [data-pieza=cadenas] select").Should().BeEmpty();
        cut.FindAll("[data-pieza=historial-cadenas] tbody tr").Should().BeEmpty();
        _mediador.Enviadas.OfType<ObtenerConfiguracionInboundQuery>().Should().ContainSingle();
        VolverARecientes(cut);
    }

    [Theory]
    [InlineData("Tenant.Suspendido", "solicitar la reactivación")]
    [InlineData("Comercial.Suspendido", "solicitar la reactivación")]
    [InlineData("Comercial.SoloLectura", "pago pendiente")]
    [InlineData("Autorizacion.SoloLectura", "Tu rol solo permite consultar", true)]
    [InlineData("Autorizacion.SesionPrivilegiadaSoloLectura", "Esta sesión privilegiada es de solo lectura", true)]
    [InlineData("Autorizacion.ComandoInboundSinLineaInbound", "Valida no está vigente", true)]
    public void El_rechazo_previo_al_guardado_explica_como_salir_sin_exponer_el_error(string codigo, string aviso, bool ofreceRecientes = false)
    {
        var cut = ConCadenas(ConfiguracionInboundTenant.PorOmision());
        _cambiar = _ => Result.Fallo(Error.Crear(codigo, "Detalle interno"));

        ElegirModo(cut, CadenaInbound.DocumentoCaducado, ModoCadena.Activa).Click();

        cut.Find("[data-pieza=cadenas]").TextContent.Should().Contain("Solo lectura").And.Contain(aviso)
            .And.NotContain("Administrador").And.NotContain("Detalle interno");
        cut.FindAll("[data-pieza=cadenas] button, [data-pieza=cadenas] select").Should().BeEmpty();
        if (ofreceRecientes) VolverARecientes(cut);
    }

    private void VolverARecientes(IRenderedComponent<GobiernoDeInbound> cut)
    {
        var recientes = cut.Find("[data-pieza=historial-cadenas] button");
        recientes.TextContent.Trim().Should().Be("Volver a los cambios más recientes");
        recientes.Click();
        _mediador.Enviadas.OfType<ObtenerConfiguracionInboundQuery>().Should().HaveCount(2)
            .And.OnlyContain(q => q.AntesDeVersion == null);
        _mediador.Enviadas.OfType<CambiarInterruptorCadenaInboundCommand>().Should().ContainSingle();
    }

    [Fact]
    public async Task La_seleccion_obsoleta_impide_que_la_paginacion_reactive_la_edicion()
    {
        var cut = ConCadenas(ConCambios(101));
        var anteriores = cut.FindComponents<Boton>().Single(b => b.Markup.Contains("Ver cambios anteriores", StringComparison.Ordinal)).Instance.OnClick;
        _cambiar = _ => Result.Fallo(Error.Crear("Contexto.SeleccionObsoleta", "Detalle interno"));

        ElegirModo(cut, CadenaInbound.DocumentoCaducado, ModoCadena.Activa).Click();
        await cut.InvokeAsync(() => anteriores.InvokeAsync());

        cut.Find("[data-pieza=cadenas]").TextContent.Should().Contain("Vuelve a cargar la página").And.NotContain("Detalle interno");
        cut.FindAll("[data-pieza=cadenas] button, [data-pieza=cadenas] select, [data-pieza=historial-cadenas] button").Should().BeEmpty();
        _mediador.Enviadas.OfType<ObtenerConfiguracionInboundQuery>().Should().ContainSingle();
    }

    [Theory]
    [InlineData("ConfiguracionInbound.Invalida")]
    [InlineData("Autorizacion.Desconocida")]
    public void Un_cambio_rechazado_muestra_el_aviso_localizado_y_recarga_sin_reintentar(string codigo)
    {
        var cut = ConCadenas(ConfiguracionInboundTenant.PorOmision());
        _cambiar = _ => Result.Fallo(Error.Crear(codigo, "Detalle interno"));

        ElegirModo(cut, CadenaInbound.DocumentoCaducado, ModoCadena.Activa).Click();

        cut.Find("[data-pieza=cadenas] tbody tr").TextContent.Should().Contain("No se pudo guardar el modo").And.NotContain("Detalle interno");
        cut.Find("[data-pieza=cadenas] button").HasAttribute("disabled").Should().BeFalse();
        _mediador.Enviadas.OfType<CambiarInterruptorCadenaInboundCommand>().Should().ContainSingle();
        _mediador.Enviadas.OfType<ObtenerConfiguracionInboundQuery>().Should().HaveCount(2);
    }

    [Fact]
    public async Task El_doble_clic_con_el_comando_pendiente_solo_envia_un_comando()
    {
        var pausa = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        var mediador = new MediadorPorFuncion(p => p is CambiarInterruptorCadenaInboundCommand
            ? pausa.Task : _leer((ObtenerConfiguracionInboundQuery)p));
        Services.AddSingleton<ISender>(mediador);
        var cut = ConCadenas(ConfiguracionInboundTenant.PorOmision());
        ElegirModo(cut, CadenaInbound.DocumentoCaducado, ModoCadena.Activa);
        var guardar = cut.FindComponents<Boton>().Single(b => b.Markup.Contains("Guardar modo", StringComparison.Ordinal)).Instance.OnClick;

        // Los dos eventos ya estaban en cola antes de deshabilitar el botón. Aún no ha empezado la recarga.
        await cut.InvokeAsync(async () =>
        {
            var primero = guardar.InvokeAsync();
            var segundo = guardar.InvokeAsync();
            try
            {
                mediador.Enviadas.OfType<CambiarInterruptorCadenaInboundCommand>().Should().ContainSingle();
                mediador.Enviadas.OfType<ObtenerConfiguracionInboundQuery>().Should().ContainSingle();
            }
            finally
            {
                pausa.SetResult(Result.Exito());
            }
            await Task.WhenAll(primero, segundo);
        });
        mediador.Enviadas.OfType<ObtenerConfiguracionInboundQuery>().Should().HaveCount(2);
    }

    [Fact]
    public async Task El_doble_clic_con_la_recarga_en_curso_solo_envia_un_comando()
    {
        var cut = ConCadenas(ConfiguracionInboundTenant.PorOmision());
        ElegirModo(cut, CadenaInbound.DocumentoCaducado, ModoCadena.Activa);
        var guardar = cut.FindComponents<Boton>().Single(b => b.Markup.Contains("Guardar modo", StringComparison.Ordinal)).Instance.OnClick;
        var pausa = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _permiso.Respuesta = pausa.Task;

        var primero = cut.InvokeAsync(() => guardar.InvokeAsync());
        var segundo = cut.InvokeAsync(() => guardar.InvokeAsync());
        try
        {
            await cut.WaitForAssertionAsync(() => cut.Find("[data-pieza=cadenas] select").HasAttribute("disabled").Should().BeTrue());
        }
        finally
        {
            pausa.SetResult(true);
        }
        await Task.WhenAll(primero, segundo);

        _mediador.Enviadas.OfType<CambiarInterruptorCadenaInboundCommand>().Should().ContainSingle();
        cut.FindAll("[data-pieza=historial-cadenas] tbody tr").Should().ContainSingle();
    }

    [Fact]
    public void Si_se_pierde_la_respuesta_tras_guardar_se_consulta_el_resultado_sin_repetir_el_cambio()
    {
        var configuracion = ConfiguracionInboundTenant.PorOmision();
        var cut = ConCadenas(configuracion);
        _cambiar = cambio =>
        {
            configuracion.CambiarModo(cambio.Cadena, cambio.Modo, Autor, Instante);
            throw new TimeoutException();
        };

        ElegirModo(cut, CadenaInbound.DocumentoCaducado, ModoCadena.Activa).Click();

        cut.Find("[data-pieza=cadenas] tbody td:nth-child(2)").TextContent.Should().Contain("Activa").And.Contain("No se recibió la respuesta");
        cut.FindAll("[data-pieza=historial-cadenas] tbody tr").Should().ContainSingle();
        _mediador.Enviadas.OfType<CambiarInterruptorCadenaInboundCommand>().Should().ContainSingle();
    }

    [Fact]
    public void Si_falla_la_recarga_tras_guardar_se_bloquea_la_edicion_hasta_recuperar_la_version()
    {
        var configuracion = ConfiguracionInboundTenant.PorOmision();
        var cut = ConCadenas(configuracion);
        _leer = _ => throw new TimeoutException();

        ElegirModo(cut, CadenaInbound.DocumentoCaducado, ModoCadena.Activa).Click();

        cut.Find("[data-pieza=cadenas] [role=alert]").TextContent.Should().Contain("No se pudo comprobar el modo actual");
        cut.FindAll("[data-pieza=cadenas] button").Should().HaveCount(10).And.OnlyContain(b => b.HasAttribute("disabled"));
        _leer = _ => Lectura(configuracion);
        cut.Find("[data-pieza=historial-cadenas] button").Click();

        cut.Find("[data-pieza=cadenas] button").HasAttribute("disabled").Should().BeFalse();
        cut.Find("[data-pieza=cadenas]").TextContent.Should().Contain("Versión 1.");
        _mediador.Enviadas.OfType<CambiarInterruptorCadenaInboundCommand>().Should().ContainSingle();
    }

    [Fact]
    public void Sin_permiso_o_sin_linea_vigente_la_consulta_nula_no_revela_datos()
    {
        var cut = Render<GobiernoDeInbound>();

        cut.Find(".contenedor-pagina").TextContent.Should().Contain("Reglas de validación")
            .And.Contain("Estos ajustes no están disponibles para tu cuenta en esta organización.");
        _mediador.Enviadas.Should().ContainSingle().Which.Should().BeOfType<ObtenerConfiguracionInboundQuery>();
        cut.FindAll("[data-pieza=cadenas], [data-pieza=historial-cadenas], [role=switch]").Should().BeEmpty();
        cut.Markup.Should().NotContain("Gobierno de Inbound").And.NotContain("gobierno de Inbound");
    }

    private static ConfiguracionInboundTenant ConCambios(int cantidad)
    {
        var configuracion = ConfiguracionInboundTenant.PorOmision();
        for (var i = 0; i < cantidad; i++)
            configuracion.CambiarModo(CadenaInbound.CierreDelDia, i % 2 == 0 ? ModoCadena.Activa : ModoCadena.Apagada, Autor, Instante);
        return configuracion;
    }

    [Fact]
    public void Con_exactamente_cien_cambios_no_se_ofrecen_cambios_anteriores()
    {
        _leer = _ => Lectura(ConCambios(100));

        var cut = Render<GobiernoDeInbound>();

        cut.FindAll("[data-pieza=historial-cadenas] tbody tr").Should().HaveCount(100);
        cut.FindAll("[data-pieza=historial-cadenas] button").Should().BeEmpty();
    }

    [Fact]
    public void Al_recorrer_el_historial_solo_se_piden_lecturas_con_la_version_excluida()
    {
        var configuracion = ConCambios(ObtenerConfiguracionInboundQuery.MaximoCambiosHistorial + 1);
        _leer = q => Lectura(configuracion, q.AntesDeVersion);

        var cut = Render<GobiernoDeInbound>();

        cut.FindAll("[data-pieza=historial-cadenas] tbody tr").Should().HaveCount(ObtenerConfiguracionInboundQuery.MaximoCambiosHistorial);
        cut.Find("[data-pieza=historial-cadenas] button").Click();
        cut.FindAll("[data-pieza=historial-cadenas] tbody tr").Should().ContainSingle().Which.Children[0].TextContent.Should().Be("1");
        cut.Find("[data-pieza=historial-cadenas] button").Click();
        cut.FindAll("[data-pieza=historial-cadenas] tbody tr").Should().HaveCount(ObtenerConfiguracionInboundQuery.MaximoCambiosHistorial);
        _mediador.Enviadas.Cast<ObtenerConfiguracionInboundQuery>().Select(q => q.AntesDeVersion).Should().Equal(new int?[] { null, 2, null });
        _gobierno.Guardadas.Should().BeEmpty();
    }

    [Fact]
    public void Si_falla_la_paginacion_se_conservan_las_cadenas_y_se_puede_volver_a_los_cambios_recientes()
    {
        var configuracion = ConCambios(101);
        _leer = q => q.AntesDeVersion is null ? Lectura(configuracion) : throw new InvalidOperationException();
        var cut = Render<GobiernoDeInbound>();

        cut.Find("[data-pieza=historial-cadenas] button").Click();

        cut.FindAll("[data-pieza=cadenas] tbody tr").Should().HaveCount(10);
        cut.FindAll("[data-pieza=historial-cadenas] tbody tr").Should().HaveCount(100);
        cut.Find("[data-pieza=historial-cadenas] [role=alert]").TextContent.Should().Contain("No se pudo actualizar el historial.");
        cut.FindAll("[data-pieza=historial-cadenas] button").Single(b => b.TextContent.Trim() == "Volver a los cambios más recientes").Click();

        cut.FindAll("[data-pieza=historial-cadenas] [role=alert]").Should().BeEmpty();
        cut.Find("[data-pieza=historial-cadenas] button").TextContent.Trim().Should().Be("Ver cambios anteriores");
        _mediador.Enviadas.Cast<ObtenerConfiguracionInboundQuery>().Select(q => q.AntesDeVersion).Should().Equal(new int?[] { null, 2, null });
    }

    [Fact]
    public void Si_la_consulta_devuelve_null_al_paginar_se_retiran_los_datos_anteriores()
    {
        _leer = q => q.AntesDeVersion is null ? Lectura(ConCambios(101)) : null;
        var cut = Render<GobiernoDeInbound>();

        cut.Find("[data-pieza=historial-cadenas] button").Click();

        cut.FindAll("[data-pieza=cadenas], [data-pieza=historial-cadenas]").Should().BeEmpty();
        cut.Find(".contenedor-pagina").TextContent.Should().Contain("Estos ajustes no están disponibles para tu cuenta en esta organización.");
    }

    [Fact]
    public void El_error_de_lectura_de_cadenas_permite_reintentar_sin_confundirse_con_la_convalidacion()
    {
        _leer = _ => throw new InvalidOperationException();
        var cut = Render<GobiernoDeInbound>();
        cut.Find(".contenedor-pagina").TextContent.Should().Contain("No se pudieron cargar las automatizaciones")
            .And.Contain("La convalidación entre organizaciones aún no está disponible.");

        _leer = _ => Lectura(ConfiguracionInboundTenant.PorOmision());
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Reintentar").Click();

        cut.FindAll("[data-pieza=cadenas] tbody tr").Should().HaveCount(10);
        cut.Markup.Should().NotContain("No se pudieron cargar las automatizaciones");
        _mediador.Enviadas.Should().HaveCount(2).And.OnlyContain(p => p is ObtenerConfiguracionInboundQuery);
    }

    [Theory]
    [InlineData("es-ES", "Cambiar modo", "aún no está disponible", "Termina la jornada", "Apagada", "Solo proponer", "no quita los bloqueos de acceso ni las revocaciones")]
    [InlineData("ca-ES", "Canvia el mode", "encara no està disponible", "Acaba la jornada", "Desactivada", "Només proposar", "no elimina els bloquejos d’accés ni les revocacions")]
    public void Todas_las_cadenas_y_modos_tienen_rotulo_en_la_tabla_y_el_historial(
        string cultura, string accion, string pendiente, string cierre, string apagada, string proponer, string aviso)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultura);
            var configuracion = ConfiguracionInboundTenant.PorOmision();
            foreach (var modo in Enum.GetValues<ModoCadena>())
                configuracion.CambiarModo(CadenaInbound.CierreDelDia, modo, Autor, Instante);
            foreach (var modo in Enum.GetValues<ModoAltaPorCif>())
                configuracion.CambiarAltaPorCif(modo, Autor, Instante);
            _leer = _ => Lectura(configuracion);

            var cut = Render<GobiernoDeInbound>();

            cut.FindAll("[data-pieza=cadenas] tbody tr").Should().HaveCount(Enum.GetValues<CadenaInbound>().Length);
            foreach (var fila in cut.FindAll("[data-pieza=cadenas] tbody tr"))
                fila.QuerySelector("button")!.GetAttribute("aria-label").Should().Be($"{accion} de «{fila.Children[0].TextContent.Trim()}»");
            cut.Find("[data-pieza=cadenas]").TextContent.Should().Contain(accion).And.Contain(pendiente).And.Contain(aviso)
                .And.NotContain("Sin información").And.NotContain("Sense informació");
            cut.Find("[data-pieza=historial-cadenas]").TextContent.Should().Contain(cierre).And.Contain(apagada).And.Contain(proponer)
                .And.NotContain("Sin información").And.NotContain("Sense informació");
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public void Sin_cambios_en_el_registro_lo_dice_sin_pintar_una_tabla_vacia()
    {
        _gobierno.Datos = GobiernoEjemplo() with { Registro = [] };

        var cut = GobiernoConGuardado();

        cut.Find("[data-pieza=registro-vacio]").TextContent.Should().Contain("Todavía no se ha cambiado ningún ajuste.");
        cut.FindAll("[data-pieza=registro] table").Should().BeEmpty();
    }

    [Fact]
    public void La_tabla_de_reglas_se_desplaza_dentro_de_la_tarjeta_y_cada_fila_tiene_su_accion()
    {
        _reglas.Datos = ReglasEjemplo();

        var cut = Render<ReglasAvisoInbound>();

        cut.Find(".tarjeta-listado .ra-desplazable > table.ra-tabla").Should().NotBeNull();
        cut.FindAll("tr[data-regla].fila-pulsable .nombre-abre-vista-rapida").Should().NotBeEmpty();
        cut.HasComponent<CaeManager.Web.Components.DesignSystem.AtajosListaTeclado>().Should().BeTrue();
    }

    [Fact]
    public async Task El_gobierno_pinta_las_secciones_y_guarda_solo_si_hay_cambios()
    {
        _gobierno.Datos = GobiernoEjemplo();
        var cut = GobiernoConGuardado();

        foreach (var rotulo in new[] { "Convalidación entre organizaciones", "Con qué organizaciones", "Qué tipos de requisito", "Condición fija", "Validado por convalidación",
                     "Validación automática por tipo de documento", "Próximamente", "Quién gestiona", "Gestiones CAE Ebro S.L.", "Permiso para gestionar", "Registro de cambios",
                     "Sin cambios por guardar." })
            cut.Markup.Should().Contain(rotulo);
        // D2: la pantalla habla en llano; ni el modelo interno (Asignación de Operación, Operador CAE, Gestor CAE) ni el producto (Inbound).
        foreach (var jerga in new[] { "Asignación de Operación", "Operador CAE", "Gestor CAE", "Gestores CAE", "Inbound" })
            cut.Find(".contenedor-pagina").TextContent.Should().NotContain(jerga);
        var auto = cut.Find("[data-pieza=validacion-automatica] [role=switch]");
        auto.HasAttribute("disabled").Should().BeTrue("la validación automática llega en la ola siguiente");
        cut.Find("[data-pieza=registro]").TextContent.Should().Contain("02/11/2026 11:05").And.Contain("Elena Gracia Sanz");
        cut.FindAll("button").Last(b => b.TextContent.Trim() == "Guardar").HasAttribute("disabled").Should().BeTrue();

        cut.FindAll("[data-pieza=convalidacion] input[type=checkbox]").First(c => c.ParentElement!.TextContent.Contains("Plásticos Jalón")).Change(true);

        cut.Markup.Should().Contain("Hay cambios sin guardar.");
        cut.FindAll("button").Last(b => b.TextContent.Trim() == "Guardar").Click();
        await cut.WaitForAssertionAsync(() => _gobierno.Guardadas.Should().ContainSingle());
        _gobierno.Guardadas.Single().Tenants.Should().BeEquivalentTo([TenantConservas, TenantPlasticos]);
        _gobierno.Guardadas.Single().Tipos.Should().BeEquivalentTo(["trabajador/aptitud"]);
    }

    [Fact]
    public void El_gobierno_se_niega_a_si_mismo_con_un_encargo_no_pleno()
    {
        _leer = _ => Lectura(ConfiguracionInboundTenant.PorOmision());
        _gobierno.Datos = GobiernoEjemplo();
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Role, Roles.Administrador), new Claim(CaeManager.Web.Services.RolEfectivoDelWorkspaceMiddleware.TipoClaimEncargoAdministracion, "1")], "prueba"));
        Services.AddScoped<Microsoft.AspNetCore.Components.Authorization.AuthenticationStateProvider>(_ => new EstadoDePrueba(principal));

        var cut = Render<GobiernoDeInbound>();

        cut.Markup.Should().Contain("no están disponibles con el encargo de administración");
        _mediador.Enviadas.Should().BeEmpty();
        cut.FindAll("[data-pieza=cadenas], [data-pieza=historial-cadenas]").Should().BeEmpty();
        cut.FindAll("[role=switch]").Should().BeEmpty();
    }

    [Fact]
    public void Con_la_convalidacion_apagada_sus_opciones_quedan_deshabilitadas()
    {
        _gobierno.Datos = GobiernoEjemplo(activa: false);

        var cut = GobiernoConGuardado();

        cut.Find("[data-pieza=convalidacion] [role=switch]").GetAttribute("aria-checked").Should().Be("false");
        cut.FindAll("[data-pieza=convalidacion] input[type=checkbox]").Should().OnlyContain(c => c.HasAttribute("disabled"));
    }

    // ---------------------------------------------------------------- Alineación con Outbound: cabecera, barra de filtros y marco de lista

    [Fact]
    public void Las_reglas_de_aviso_usan_la_cabecera_sin_antetitulo()
    {
        _reglas.Datos = ReglasEjemplo();

        var cut = Render<ReglasAvisoInbound>();

        cut.Find("h1").TextContent.Should().Contain("Reglas de aviso");
        cut.FindAll(".cabecera-pagina-kicker").Should().BeEmpty("el grupo del menú ya está en las migas: Outbound tampoco pone antetítulo");
    }

    [Fact]
    public void El_gobierno_usa_la_cabecera_sin_antetitulo_y_el_marco_de_lista_de_diseño_y_sus_interruptores_siguen_siendo_switch()
    {
        _gobierno.Datos = GobiernoEjemplo();

        var cut = Render<GobiernoDeInbound>();

        cut.Find("h1").TextContent.Should().Contain("Reglas de validación").And.NotContain("Inbound");
        cut.FindAll(".cabecera-pagina-kicker").Should().BeEmpty();
        cut.Find(".contenedor-pagina").ClassList.Should().Contain("lista-design");
        var interruptores = cut.FindAll("[role=switch]");
        interruptores.Should().HaveCountGreaterThan(1);
        interruptores.Should().OnlyContain(s => s.HasAttribute("aria-checked"), "PastillaInterruptor es una pastilla con aria-pressed y no sustituye a un switch de ajuste");
        cut.FindAll("[aria-pressed][role=switch]").Should().BeEmpty();
    }


    // ---------------------------------------------------------------- Revisión del revisor-puente: propiedades que faltaban

    [Fact]
    public void Un_rechazo_del_servidor_no_se_confunde_con_la_pantalla_sin_backend()
    {
        _reglas.ErrorCarga = true;
        _gobierno.Rechazo = "Sin permiso sobre el gobierno";

        Render<ReglasAvisoInbound>().Markup.Should().Contain("No se pudieron cargar las reglas").And.NotContain("no están disponibles");
        Render<GobiernoDeInbound>().Markup.Should().Contain("No se pudieron cargar las reglas de validación").And.Contain("Sin permiso sobre el gobierno").And.NotContain("no está disponible");
    }

    [Fact]
    public async Task Eliminar_una_regla_propia_pide_confirmacion_y_no_borra_hasta_confirmar()
    {
        _reglas.Datos = ReglasEjemplo();
        var cut = Render<ReglasAvisoInbound>();
        var propia = _reglas.Datos.Reglas.First(r => !r.Ajustes.DeSerie);

        cut.Find($"button[aria-label='Eliminar la regla {propia.Ajustes.Nombre}']").Click();

        _reglas.Comandos.Should().BeEmpty("un clic no elimina: antes hay que confirmar");
        cut.Markup.Should().Contain("Se eliminará la regla").And.Contain("No se puede deshacer");
        cut.FindAll("button").Last(b => b.TextContent.Trim() == "Eliminar regla").Click();
        await cut.WaitForAssertionAsync(() => _reglas.Comandos.Should().ContainSingle().Which.Referencia.Should().Be(propia.Referencia));
    }

    [Fact]
    public void Activar_la_convalidacion_sin_ninguna_organizacion_o_tipo_no_se_puede_guardar_y_una_busqueda_sin_resultados_lo_dice()
    {
        var vacio = GobiernoEjemplo(activa: false) with { Convalidacion = new ConvalidacionConfigurada(false, [], []) };
        _gobierno.Datos = vacio;
        var cut = GobiernoConGuardado();

        cut.Find("[data-pieza=convalidacion] [role=switch]").Click();

        cut.Markup.Should().Contain("Hay cambios sin guardar.");
        var guardar = cut.FindAll("button").Last(b => b.TextContent.Trim() == "Guardar");
        guardar.HasAttribute("disabled").Should().BeTrue();
        guardar.GetAttribute("title").Should().Contain("elige al menos una organización y un tipo");

        cut.Find("input[type=search]").Input("zzz");
        cut.Find("[data-pieza=sin-tipos]").TextContent.Should().Contain("Ningún tipo coincide con la búsqueda");
    }

    [Fact]
    public void Gobierno_no_se_ofrece_en_el_menu_a_un_Administrador_por_encargo_no_pleno()
    {
        var porEncargo = new ContextoMenuLateral(
            new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.Role, Roles.Administrador),
                 new Claim(CaeManager.Web.Services.RolEfectivoDelWorkspaceMiddleware.TipoClaimEncargoAdministracion, "1")], "prueba")),
            null, true, false, PerfilVocabularioTenant.Consultora, false, LineaInboundVigente: true);

        var config = CatalogoMenuLateral.Visibles(porEncargo).Single(g => g.Grupo.Id == "inbound-config");

        config.Enlaces.Select(e => e.Ruta).Should().Contain("inbound/reglas-aviso").And.NotContain("inbound/gobierno");
    }

    [Fact]
    public void Las_pantallas_de_configuracion_registran_sus_servicios_y_la_pestana_del_contrato_monta_el_panel()
    {
        var servicios = new ServiceCollection();
        servicios.AddLocalization();
        servicios.AddLogging();
        servicios.AddScoped<ISender>(_ => new EmisorConfiguracion(_reglas, _mediador));
        servicios.AddSingleton<IAutorizacionInbound>(_permiso);
        servicios.AddScoped<PuertaAccesoDatos>();
        CaeManager.Web.Features.Inbound.InboundServicios.Registrar(servicios);
        using var proveedor = servicios.BuildServiceProvider();

        proveedor.GetRequiredService<IServicioReglasAviso>().Should().BeOfType<ServicioReglasAvisoConBackend>();
        proveedor.GetRequiredService<IServicioGobiernoInbound>().Should().BeOfType<ServicioGobiernoInboundSinBackend>();
        proveedor.GetRequiredService<IConfiguracionCadenasInbound>().Should().BeOfType<ConfiguracionCadenasInboundConBackend>();

        // La pestaña «Requerimientos» del detalle del contrato monta el panel: lo fija el marcado, y no un test que renderice el panel suelto.
        var detalle = File.ReadAllText(Path.Combine(RaizDelRepositorio(), "src/CaeManager.Web/Features/Inbound/ContratosAcceso/Pages/ContratoAccesoDetalle.razor"));
        detalle.Should().Contain("<PanelRequerimientosContrato @key=\"claves.De(contrato.Id)\" ContratoId=\"@contrato.Id\" FechaFin=\"@contrato.FechaFin\"");
    }

    private static string RaizDelRepositorio()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CaeManager.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("No se encontró la raíz del repositorio.");
    }


    [Fact]
    public async Task Un_rechazo_al_escribir_se_dice_dentro_y_no_se_da_por_guardado()
    {
        // Reglas de aviso
        _reglas.Datos = ReglasEjemplo();
        _reglas.RechazoAlEscribir = AutorizacionInboundErrores.SinCapacidad;
        var reglas = Render<ReglasAvisoInbound>();
        reglas.FindAll("button").Single(b => b.TextContent.Trim() == "Añadir regla").Click();
        Escribir(reglas, "[role=dialog] input[type=text]", "Aviso a 20 días");
        Guardar(reglas).Click();
        await reglas.WaitForAssertionAsync(() => reglas.Markup.Should().Contain("No tienes permiso para cambiar"));
        reglas.Markup.Should().Contain("Añadir regla de aviso", "el panel sigue abierto");

        // Gobierno
        _gobierno.Datos = GobiernoEjemplo();
        _gobierno.RechazoAlGuardar = "Sin permiso sobre el gobierno";
        var gobierno = GobiernoConGuardado();
        gobierno.FindAll("[data-pieza=convalidacion] input[type=checkbox]").First(c => c.ParentElement!.TextContent.Contains("Plásticos Jalón")).Change(true);
        gobierno.FindAll("button").Last(b => b.TextContent.Trim() == "Guardar").Click();
        await gobierno.WaitForAssertionAsync(() => gobierno.Markup.Should().Contain("Sin permiso sobre el gobierno"));
        gobierno.Markup.Should().Contain("Hay cambios sin guardar.", "no se da por guardado");
        gobierno.FindAll("[role=switch]").Should().NotBeEmpty("la pantalla sigue con sus datos");
    }

    [Fact]
    public void Dos_tipos_con_el_mismo_nombre_en_entidades_distintas_se_marcan_por_separado()
    {
        _gobierno.Datos = GobiernoEjemplo();
        var cut = GobiernoConGuardado();

        var seguros = cut.FindAll("[data-pieza=convalidacion] input[type=checkbox]").Where(c => c.ParentElement!.TextContent.Trim() == "Seguro").ToList();
        seguros.Should().HaveCount(2);
        seguros[0].Change(true);

        cut.FindAll("[data-pieza=convalidacion] input[type=checkbox]").Where(c => c.ParentElement!.TextContent.Trim() == "Seguro")
            .Count(c => c.HasAttribute("checked")).Should().Be(1);
    }

    [Fact]
    public void La_regla_que_se_envia_solo_lleva_los_campos_de_su_disparador()
    {
        var borrador = new BorradorRegla();
        borrador.Nombre = "Aviso";
        borrador.Estados = [EstadoParaAvisoInbound.Rechazado];
        borrador.Dias = 30;

        var regla = borrador.APublica();

        regla.Estados.Should().BeEmpty("es una regla de Vencimiento");
        regla.DiasUmbral.Should().Be(30);

        borrador.Disparador = DisparadorAvisoInbound.DocumentoNuevo;
        var doc = borrador.APublica();
        doc.DiasUmbral.Should().Be(0);
        doc.RepetirCadaDias.Should().Be(0);
        doc.Estados.Should().BeEmpty();
    }

    [Fact]
    public void El_enlace_de_Reglas_de_aviso_coincide_con_los_roles_de_su_pagina()
    {
        var roles = typeof(ReglasAvisoInbound).GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true)
            .Cast<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>().Single().Roles!.Split(',');

        foreach (var rol in new[] { Roles.Administrador, Roles.DireccionCae, Roles.CoordinadorCae, Roles.GestorCae, Roles.Consulta })
        {
            var visible = CatalogoMenuLateral.Visibles(ContextoMenu(true, rol)).SelectMany(g => g.Enlaces).Any(e => e.Ruta == "inbound/reglas-aviso");
            visible.Should().Be(roles.Contains(rol), $"el menú y el [Authorize] de Reglas de aviso deben coincidir para {rol}");
        }
    }

    // ---------------------------------------------------------------- Menú y autorización

    private static ContextoMenuLateral ContextoMenu(bool lineaInbound, string rol) => new(
        new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, rol)], "prueba")),
        null, true, false, PerfilVocabularioTenant.Consultora, false, LineaInboundVigente: lineaInbound);

    [Fact]
    public void La_configuracion_de_Inbound_solo_aparece_con_la_linea_vigente_y_Gobierno_solo_al_Administrador()
    {
        CatalogoMenuLateral.Visibles(ContextoMenu(false, Roles.Administrador)).Select(g => g.Grupo.Id).Should().NotContain("inbound-config");

        var admin = CatalogoMenuLateral.Visibles(ContextoMenu(true, Roles.Administrador)).Single(g => g.Grupo.Id == "inbound-config");
        admin.Grupo.Titulo.Should().Be("Configuración");
        admin.Enlaces.Select(e => e.Ruta).Should().Contain(["inbound/reglas-aviso", "inbound/gobierno"]);

        var gestor = CatalogoMenuLateral.Visibles(ContextoMenu(true, Roles.GestorCae)).Single(g => g.Grupo.Id == "inbound-config");
        gestor.Enlaces.Select(e => e.Ruta).Should().Contain("inbound/reglas-aviso").And.NotContain("inbound/gobierno");

        CatalogoMenuLateral.Visibles(ContextoMenu(true, Roles.Consulta)).Select(g => g.Grupo.Id).Should().NotContain("inbound-config");
    }

    [Fact]
    public void Gobierno_exige_el_rol_Administrador_y_Reglas_de_aviso_no_admite_Consulta()
    {
        var gobierno = typeof(GobiernoDeInbound).GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true)
            .Cast<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>().Single();
        gobierno.Roles.Should().Be(Roles.Administrador);

        var reglas = typeof(ReglasAvisoInbound).GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true)
            .Cast<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>().Single();
        reglas.Roles!.Split(',').Should().NotContain(Roles.Consulta);
    }

    // ---------------------------------------------------------------- Vista previa de Gobierno

    private const string AvisoVista = "Vista previa: esta pantalla aún no guarda los cambios.";

    private IRenderedComponent<GobiernoDeInbound> GobiernoConGuardado() => Render<GobiernoDeInbound>(p => p.Add(c => c.VistaPrevia, false));

    private IReadOnlyList<ToastMensaje> Avisos => Services.GetRequiredService<ToastService>().Mensajes;

    [Fact]
    public void El_gobierno_marca_la_vista_previa_conserva_la_lectura_y_no_deja_guardar()
    {
        _gobierno.Datos = GobiernoEjemplo();

        var cut = Render<GobiernoDeInbound>();

        cut.Find("[data-pieza=aviso-vista-previa]").TextContent.Should().Be(AvisoVista);
        cut.Find("[data-pieza=banda]").GetAttribute("role").Should().Be("status");
        foreach (var rotulo in new[] { "Convalidación entre organizaciones", "Con qué organizaciones", "Qué tipos de requisito", "Condición fija",
                     "Validación automática por tipo de documento", "Próximamente", "Quién gestiona", "Permiso para gestionar", "Registro de cambios", "Sin cambios por guardar." })
            cut.Markup.Should().Contain(rotulo);
        cut.Find("[data-pieza=registro]").TextContent.Should().Contain("Elena Gracia Sanz");
        cut.Find("input[type=search]").HasAttribute("disabled").Should().BeFalse("buscar un tipo es leer, no guardar");

        var interruptor = cut.Find("[data-pieza=convalidacion] [role=switch]");
        interruptor.HasAttribute("disabled").Should().BeTrue();
        interruptor.GetAttribute("title").Should().Be(AvisoVista);
        var opciones = cut.FindAll("[data-pieza=convalidacion] input[type=checkbox]");
        opciones.Should().NotBeEmpty().And.OnlyContain(c => c.HasAttribute("disabled"));
        var guardar = cut.FindAll("button").Last(b => b.TextContent.Trim() == "Guardar");
        guardar.HasAttribute("disabled").Should().BeTrue();
        guardar.GetAttribute("title").Should().Be(AvisoVista);

        // Aunque se quite el `disabled` en el navegador, el servidor no anota el cambio ni guarda (bUnit no despacha a un elemento deshabilitado).
        // Tras cada acción la página se repinta y los manejadores cambian de identidad: cada elemento se vuelve a buscar.
        var interruptorLibre = cut.Find("[data-pieza=convalidacion] [role=switch]");
        interruptorLibre.RemoveAttribute("disabled");
        interruptorLibre.Click();
        var opcionLibre = cut.FindAll("[data-pieza=convalidacion] input[type=checkbox]")[0];
        opcionLibre.RemoveAttribute("disabled");
        opcionLibre.Change(true);
        var guardarLibre = cut.FindAll("button").Last(b => b.TextContent.Trim() == "Guardar");
        guardarLibre.RemoveAttribute("disabled");
        guardarLibre.Click();
        cut.Markup.Should().NotContain("Hay cambios sin guardar.").And.NotContain("Guardado.");
        _gobierno.Guardadas.Should().BeEmpty();
        Avisos.Should().BeEmpty();
    }

    [Fact]
    public void Con_la_vista_previa_apagada_ni_las_reglas_ni_el_gobierno_pintan_el_aviso()
    {
        _reglas.Datos = ReglasEjemplo();
        _gobierno.Datos = GobiernoEjemplo();

        Render<ReglasAvisoInbound>().FindAll("[data-pieza=aviso-vista-previa]").Should().BeEmpty();
        GobiernoConGuardado().FindAll("[data-pieza=aviso-vista-previa]").Should().BeEmpty();
    }

    // ---------------------------------------------------------------- Falsos

    private sealed class EstadoDePrueba(ClaimsPrincipal principal) : Microsoft.AspNetCore.Components.Authorization.AuthenticationStateProvider
    {
        public override Task<Microsoft.AspNetCore.Components.Authorization.AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new Microsoft.AspNetCore.Components.Authorization.AuthenticationState(principal));
    }

    // Las dos pantallas comparten ISender: cada petición va a su doble.
    private sealed class EmisorConfiguracion(ISender reglas, ISender cadenas) : ISender
    {
        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            (request is ObtenerConfiguracionInboundQuery or CambiarInterruptorCadenaInboundCommand or CambiarRechazoNoVisualizablesCommand ? cadenas : reglas).Send(request, cancellationToken);

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class ReglasFalso : ISender
    {
        public ReglasAvisoDto? Datos { get; set; }
        public CursorAvisos? Cursor { get; private set; }
        public bool ErrorCarga { get; set; }
        public bool SinLinea { get; set; }
        public Error? RechazoAlEscribir { get; set; }
        public TaskCompletionSource? EsperaPagina { get; set; }
        public TaskCompletionSource? EsperaGuardado { get; set; }
        public int Paginas { get; private set; }
        public List<GuardarReglaAvisoInboundCommand> Comandos { get; } = [];

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            if (request is ObtenerReglasAvisoInboundQuery consulta)
            {
                if (ErrorCarga) throw new InvalidOperationException();
                Cursor = consulta.AntesDe;
                if (Cursor is not null)
                {
                    Paginas++;
                    if (Paginas == 1 && EsperaPagina is not null) await EsperaPagina.Task;
                }
                return (TResponse)(object)(Datos is { } datos ? Result.Exito(datos)
                    : Result.Fallo<ReglasAvisoDto>(SinLinea ? ConfiguracionInboundErrores.SinLineaInbound : AutorizacionInboundErrores.SinCapacidad));
            }

            var comando = (GuardarReglaAvisoInboundCommand)(object)request;
            Comandos.Add(comando);
            if (Comandos.Count == 1 && EsperaGuardado is not null) await EsperaGuardado.Task;
            if (RechazoAlEscribir is { } error)
                return (TResponse)(object)Result.Fallo(error);

            var reglas = Datos!.Reglas.ToList();
            if (comando.Accion == AccionReglaAviso.Crear)
                reglas.Add(new(new(Guid.NewGuid(), null, 1), comando.Ajustes!, true, false));
            else
            {
                var indice = reglas.FindIndex(r => r.Referencia == comando.Referencia);
                var regla = reglas[indice];
                if (comando.Accion == AccionReglaAviso.Retirar)
                    reglas.RemoveAt(indice);
                else
                    reglas[indice] = comando.Ajustes is { } ajustes ? regla with { Ajustes = ajustes }
                        : regla with { Activa = comando.Accion == AccionReglaAviso.Reanudar };
            }
            Datos = Datos! with { Reglas = reglas };
            return (TResponse)(object)Result.Exito();
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class GobiernoFalso : IServicioGobiernoInbound
    {
        public GobiernoInbound? Datos { get; set; }

        public string? Rechazo { get; set; }

        public List<ConvalidacionConfigurada> Guardadas { get; } = [];

        public Task<RespuestaConfiguracion<GobiernoInbound>> ObtenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Rechazo is not null ? RespuestaConfiguracion<GobiernoInbound>.Rechazada(Rechazo)
                : Datos is null ? RespuestaConfiguracion<GobiernoInbound>.NoDisponible : RespuestaConfiguracion<GobiernoInbound>.Correcta(Datos));

        public string? RechazoAlGuardar { get; set; }

        public Task<RespuestaConfiguracion<GobiernoInbound>> GuardarConvalidacionAsync(ConvalidacionConfigurada configuracion, CancellationToken cancellationToken = default)
        {
            Guardadas.Add(configuracion);
            if (RechazoAlGuardar is not null) return Task.FromResult(RespuestaConfiguracion<GobiernoInbound>.Rechazada(RechazoAlGuardar));
            Datos = Datos! with { Convalidacion = configuracion };
            return Task.FromResult(RespuestaConfiguracion<GobiernoInbound>.Correcta(Datos));
        }
    }
}
