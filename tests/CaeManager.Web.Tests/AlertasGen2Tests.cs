using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Alertas.Queries.ObtenerAlertas;
using CaeManager.Application.Alertas.Queries.ObtenerSugerenciasPreventivas;
using CaeManager.Application.Contactos;
using CaeManager.Application.Empresas.Queries.ObtenerEmpresasParaSelector;
using CaeManager.Application.Reclamaciones;
using CaeManager.Application.Reclamaciones.Commands.EnviarReclamacion;
using CaeManager.Application.Reclamaciones.Commands.EnviarReclamacionEmpresa;
using CaeManager.Application.Reclamaciones.Commands.EnviarReclamacionEmpresaEmpleadora;
using CaeManager.Application.Reclamaciones.Queries.ObtenerLoteReclamacion;
using CaeManager.Application.Reclamaciones.Queries.ObtenerLoteReclamacionPorFiltro;
using CaeManager.Application.TiposDocumento.Queries.ObtenerTiposDocumento;
using CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadoresParaSelector;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Infrastructure.Comunicaciones;
using CaeManager.Web.Components.DesignSystem;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// /alertas Gen 2: la lista agrupada (por severidad o por motivo), la
/// confirmación antes de reclamar y el descarte de respuestas de lote que
/// llegan tarde.
///
/// <para>
/// <b>Lo que SÍ observa:</b> el marcado que pinta la pantalla y lo que llega
/// al mediador — cada petición queda registrada con sus parámetros, así que
/// un comando enviado sin confirmar, con otros ids o por el ámbito
/// equivocado, se ve aquí.
/// </para>
///
/// <para>
/// <b>Lo que NO observa:</b> que el envío llegue a nadie ni qué ids acepta
/// el servidor (lo revalidan los handlers, probados en Application), el
/// aspecto visual, ni la carrera de <c>ObtenerAlertasQuery</c>: su guarda de
/// versión existe, pero desde la interfaz no hay forma de lanzar dos cargas
/// a la vez (el único disparador, «Reintentar», desaparece al pulsarlo).
/// </para>
/// </summary>
public class AlertasGen2Tests : BunitContext
{
    /// <summary>TextoFechaCopiable importa clipboard.js y Modal dialogo-foco.js; el JavaScript queda fuera.</summary>
    public AlertasGen2Tests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        this.ConRolDeEscritura();
    }

    private static readonly Guid ClienteId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid EmpresaId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid DocumentoA = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid DocumentoB = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");
    private static readonly Guid ContactoCarmen = Guid.Parse("cccccccc-0000-0000-0000-000000000001");
    private static readonly Guid ContactoIgnacio = Guid.Parse("cccccccc-0000-0000-0000-000000000002");

    /// <summary>
    /// Registra TODO lo que se le envía. La respuesta puede ser un valor o una
    /// <c>Task</c> ya tipada (p. ej. la de un <see cref="TaskCompletionSource{T}"/>),
    /// para resolver respuestas fuera de orden.
    /// </summary>
    private sealed class MediatorRegistrador(Func<object, object> responder) : IMediator
    {
        public List<object> Enviados { get; } = [];

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviados.Add(request);
            var respuesta = responder(request);
            return respuesta is Task<TResponse> tarea ? tarea : Task.FromResult((TResponse)respuesta);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest
        {
            Enviados.Add(request!);
            return Task.CompletedTask;
        }

        public Task<object?> Send(object request, CancellationToken cancellationToken = default)
        {
            Enviados.Add(request);
            return Task.FromResult<object?>(null);
        }

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }

    /// <summary>Respuestas de las consultas de arranque del selector de lote: vacías, no son lo que se observa.</summary>
    private static object? RespuestaDeSelector(object peticion) => peticion switch
    {
        ObtenerTiposDocumentoQuery => (object)Array.Empty<TipoDocumentoListaDto>(),
        ObtenerTrabajadoresParaSelectorQuery => Array.Empty<TrabajadorSelectorDto>(),
        ObtenerEmpresasParaSelectorQuery => Array.Empty<EmpresaSelectorDto>(),
        _ => null
    };

    private MediatorRegistrador Registrar(Func<object, object> responder)
    {
        var mediator = new MediatorRegistrador(responder);
        Services.AddScoped<IMediator>(_ => mediator);
        Services.AddScoped<ToastService>();
        return mediator;
    }

    private static AlertaDto Alerta(EstadoDocumento estado, string tipo = "Reconocimiento médico", Guid? tipoId = null, string trabajador = "Juan Pérez") => new(
        Guid.NewGuid(), Guid.NewGuid(), trabajador, tipoId ?? Guid.NewGuid(), tipo,
        estado == EstadoDocumento.Faltante ? null : new DateOnly(2026, 10, 1), estado,
        ArchivoUrl: null, CentroNombre: "Centro Zorrotzaurre");

    private IRenderedComponent<Features.Alertas.Pages.Alertas> RenderizarLista(params AlertaDto[] alertas)
    {
        Registrar(peticion => peticion switch
        {
            ObtenerAlertasQuery => (IReadOnlyList<AlertaDto>)alertas,
            ObtenerSugerenciasPreventivasQuery => (IReadOnlyList<SugerenciaPreventivaDto>)[],
            _ => throw new NotSupportedException($"Petición no prevista en este test: {peticion.GetType().Name}.")
        });
        Services.GetRequiredService<NavigationManager>().NavigateTo("alertas");
        return Render<Features.Alertas.Pages.Alertas>();
    }

    /// <summary>El Centro que adelanta va con la fecha, no en la columna Centro, que solo se rellena en las faltantes.</summary>
    [Fact]
    public async Task La_celda_del_vencimiento_dice_el_Centro_que_lo_adelanta_y_la_fecha_del_documento()
    {
        var adelantada = Alerta(EstadoDocumento.Vencido) with
        {
            Adelanto = new(new DateOnly(2027, 6, 30), [new(Guid.NewGuid(), "Planta Norte", new DateOnly(2026, 10, 1), Guid.NewGuid())])
        };
        var cut = RenderizarLista(adelantada);
        await AbrirGrupos(cut);

        var lineas = cut.FindAll("td .vencimiento-centros-linea");
        lineas.Select(e => e.TextContent).Should().Equal("en Planta Norte", "Vencimiento del documento: 30/06/2027");
        lineas[0].Closest("td")!.TextContent.Should().Contain("01/10/2026", "va en la celda de la fecha que manda");
        cut.Markup.Should().Contain("Centro Zorrotzaurre");
    }

    private static List<string> TitulosDeGrupo(IRenderedComponent<Features.Alertas.Pages.Alertas> cut) =>
        cut.FindAll(".alertas-grupo-titulo").Select(e => e.TextContent.Trim()).ToList();

    private static List<string> InsigniasDeGrupo(IRenderedComponent<Features.Alertas.Pages.Alertas> cut) =>
        cut.FindAll(".alertas-grupo-cabecera .badge").Select(e => e.TextContent.Trim()).ToList();

    /// <summary>Los bloques llegan plegados: despliega todos para leer sus filas.</summary>
    private static async Task AbrirGrupos(IRenderedComponent<Features.Alertas.Pages.Alertas> cut)
    {
        // Cada pulsación repinta: se vuelve a buscar la cabecera en vez de reutilizar elementos viejos.
        for (var i = 0; i < cut.FindAll(".alertas-grupo-cabecera").Count; i++)
            await cut.FindAll(".alertas-grupo-cabecera")[i].ClickAsync(new MouseEventArgs());
    }

    private static IElement CabeceraDeGrupo(IRenderedComponent<Features.Alertas.Pages.Alertas> cut, string titulo) =>
        cut.FindAll(".alertas-grupo-cabecera").Single(b => b.QuerySelector(".alertas-grupo-titulo")!.TextContent.Trim() == titulo);

    // ---------------------------------------------------------------- Procedencia de «Pendiente» (Faltante)

    private static void AbrirProcedencia(IRenderedComponent<Features.Alertas.Pages.Alertas> cut) =>
        cut.FindAll(".seccion-colapsable-cabecera")
            .Single(b => b.TextContent.Contains("¿De dónde sale esta lista?")).Click();

    /// <summary>
    /// D-33: la procedencia ocupaba cuatro líneas antes de la primera fila. Plegada por defecto:
    /// el texto no está en el marcado hasta que se abre, y abrirla lo muestra.
    /// </summary>
    [Fact]
    public void La_procedencia_va_plegada_por_defecto_y_se_abre_a_demanda()
    {
        var cut = RenderizarLista();

        var cabecera = cut.FindAll(".seccion-colapsable-cabecera")
            .Single(b => b.TextContent.Contains("¿De dónde sale esta lista?"));
        cabecera.GetAttribute("aria-expanded").Should().Be("false");
        cut.FindAll(".alertas-procedencia").Should().BeEmpty("plegada, la ayuda no empuja la primera fila");

        cabecera.Click();

        cut.FindAll(".alertas-procedencia").Should().ContainSingle();
    }

    /// <summary>
    /// «Falta» sale de ResolucionTipoDocumentoCentro.Aplica: la fila del centro
    /// si existe y, si no, el valor general del tipo (Requerido == Si). Un
    /// texto que lo atribuye solo al centro miente en los centros que no han
    /// configurado nada. Y es configuración, no norma: nada de «obligatorio».
    /// </summary>
    [Fact]
    public void La_procedencia_nombra_la_configuracion_del_centro_y_el_valor_general_del_tipo()
    {
        var cut = RenderizarLista();
        AbrirProcedencia(cut);

        var procedencia = cut.Find(".alertas-procedencia").TextContent;
        procedencia.Should().Contain("los que ese centro tiene configurados")
            .And.Contain("si el centro no dice nada de un tipo, los tipos de documento que se piden siempre",
                "sin fila del centro, manda el valor general del tipo de documento");
        procedencia.Should().NotContain("lo que los centros tienen configurado como obligatorio",
            "esa frase atribuía «Falta» solo al centro");
        procedencia.Should().NotContainEquivalentOf("obligatori", "es configuración, no una obligación legal");
    }

    [Fact]
    public void La_descripcion_del_bloque_Falta_nombra_las_dos_procedencias()
    {
        var cut = RenderizarLista(Alerta(EstadoDocumento.Faltante));

        var meta = CabeceraDeGrupo(cut, "Pendiente").QuerySelector(".alertas-grupo-meta")!.TextContent;
        meta.Should().Contain("porque ese centro lo tiene configurado")
            .And.Contain("si el centro no dice nada, porque el tipo de documento se pide siempre");
        meta.Should().NotContainEquivalentOf("obligatori", "es configuración, no una obligación legal");
    }

    // ---------------------------------------------------------------- Agrupación

    [Fact]
    public void Por_defecto_agrupa_por_severidad_del_mas_grave_al_menos_grave_con_su_recuento()
    {
        var cut = RenderizarLista(
            Alerta(EstadoDocumento.Proximo), Alerta(EstadoDocumento.Faltante), Alerta(EstadoDocumento.Vencido),
            Alerta(EstadoDocumento.Urgente), Alerta(EstadoDocumento.Vencido));

        TitulosDeGrupo(cut).Should().Equal(["Vencido", "Pendiente", "Por vencer (urgente)", "Por vencer"],
            "el orden es de gravedad, no el de la consulta (que pone Faltante primero); Urgente y Próximo son dos grupos y no pueden titularse igual");
        InsigniasDeGrupo(cut).Should().Equal(["2", "1", "1", "1"]);
    }

    [Fact]
    public async Task Agrupar_por_motivo_hace_un_bloque_por_tipo_de_documento_y_lleva_la_severidad_a_la_fila()
    {
        var tipoFormacion = Guid.NewGuid();
        var tipoReconocimiento = Guid.NewGuid();
        var cut = RenderizarLista(
            Alerta(EstadoDocumento.Proximo, "Reconocimiento médico", tipoReconocimiento, "Ana García"),
            Alerta(EstadoDocumento.Vencido, "Formación PRL", tipoFormacion, "Diego Manrique"),
            Alerta(EstadoDocumento.Proximo, "Formación PRL", tipoFormacion, "Lucía Bengoa"));

        await cut.FindAll(".alertas-agrupar button").Single(b => b.TextContent.Trim() == "Motivo").ClickAsync(new MouseEventArgs());

        TitulosDeGrupo(cut).Should().Equal(["Formación PRL", "Reconocimiento médico"],
            "un bloque por tipo, el que tiene algo vencido delante");
        InsigniasDeGrupo(cut).Should().Equal(["Vencido", "Por vencer"], "la insignia es la peor severidad del bloque");

        await AbrirGrupos(cut);
        var formacion = cut.FindAll(".alertas-grupo")[0];
        formacion.QuerySelectorAll("thead th").Select(t => t.TextContent.Trim()).Should().Contain("Severidad");
        formacion.QuerySelectorAll("tbody tr").Select(f => f.TextContent).Should().SatisfyRespectively(
            f => f.Should().Contain("Diego Manrique").And.Contain("Vencido"),
            f => f.Should().Contain("Lucía Bengoa").And.Contain("Por vencer"));
    }

    [Fact]
    public async Task Los_bloques_llegan_plegados_y_desplegar_uno_no_toca_los_demas()
    {
        var cut = RenderizarLista(
            Alerta(EstadoDocumento.Vencido, trabajador: "Juan Pérez"),
            Alerta(EstadoDocumento.Proximo, trabajador: "Lucía Bengoa"));

        CabeceraDeGrupo(cut, "Vencido").GetAttribute("aria-expanded").Should().Be("false");
        cut.Markup.Should().NotContain("Juan Pérez", "los bloques llegan plegados");
        cut.Markup.Should().NotContain("Lucía Bengoa", "los bloques llegan plegados");

        await CabeceraDeGrupo(cut, "Vencido").ClickAsync(new MouseEventArgs());

        CabeceraDeGrupo(cut, "Vencido").GetAttribute("aria-expanded").Should().Be("true");
        cut.Markup.Should().Contain("Juan Pérez");
        cut.Markup.Should().NotContain("Lucía Bengoa", "desplegar un bloque no toca los demás");
    }

    /// <summary>
    /// La paginación corta los bloques. La insignia no puede contar solo lo que
    /// cabe en la página: diría 20 donde hay 25 vencidos.
    /// </summary>
    [Fact]
    public async Task La_insignia_cuenta_todo_el_bloque_aunque_la_pagina_solo_muestre_una_parte()
    {
        var cut = RenderizarLista(Enumerable.Range(0, 25).Select(_ => Alerta(EstadoDocumento.Vencido)).ToArray());
        await AbrirGrupos(cut);

        InsigniasDeGrupo(cut).Should().Equal(["25"]);
        cut.Find(".alertas-grupo-meta").TextContent.Should().Contain("20 en esta página");
        cut.FindAll(".alertas-grupo tbody tr").Should().HaveCount(20, "el tamaño de página por defecto sigue siendo 20");
    }

    // ---------------------------------------------------------------- Reclamación con confirmación

    private static LoteReclamacionAgrupadoDto LoteCliente(string nombre = "Refrielectric S.A.", params Guid[] documentos) => new(
        ClienteId, nombre, AmbitoAplicacion.Trabajador, UltimaReclamacionFechaUtc: null,
        (documentos.Length == 0 ? [DocumentoA, DocumentoB] : documentos)
            .Select((id, i) => new DocumentoReclamableDto(
                id, Guid.NewGuid(), $"Trabajador {i + 1}", Guid.NewGuid(), i == 0 ? "Formación PRL" : "Reconocimiento médico",
                new DateOnly(2026, 8, 30), EstadoDocumento.Vencido))
            .ToList(),
        UltimaReclamacionConversacionId: null,
        [
            new DestinatarioAgendaDto(ContactoCarmen, "Carmen Ruiz", "carmen.ruiz@refrielectric.es", ["Formación PRL"]),
            new DestinatarioAgendaDto(ContactoIgnacio, "Ignacio Vera", "rrhh@refrielectric.es", ["Reconocimiento médico"])
        ]);

    private static LoteReclamacionAgrupadoDto LoteEmpresa(string nombre) => new(
        EmpresaId, nombre, AmbitoAplicacion.Empresa, UltimaReclamacionFechaUtc: null,
        [new DocumentoReclamableDto(DocumentoA, null, null, Guid.NewGuid(), "Seguro de responsabilidad civil", new DateOnly(2026, 9, 1), EstadoDocumento.Vencido)],
        UltimaReclamacionConversacionId: null,
        [new DestinatarioAgendaDto(ContactoCarmen, "Carmen Ruiz", "carmen.ruiz@refrielectric.es", ["Seguro"])]);

    /// <param name="lotes">Respuesta de cada ObtenerLoteReclamacionPorFiltroQuery, por orden de llegada.</param>
    private (IRenderedComponent<Features.Alertas.Pages.Alertas> Cut, MediatorRegistrador Mediator) RenderizarConLote(
        Func<object, object>? alEnviar = null, params IReadOnlyList<LoteReclamacionAgrupadoDto>[] lotes)
    {
        var llamadasLote = 0;
        var mediator = Registrar(peticion => RespuestaDeSelector(peticion) ?? peticion switch
        {
            ObtenerAlertasQuery => (object)Array.Empty<AlertaDto>(),
            ObtenerSugerenciasPreventivasQuery => (IReadOnlyList<SugerenciaPreventivaDto>)[],
            ObtenerLoteReclamacionPorFiltroQuery { Filtro.TipoDocumentoIds.Count: > 0 } => lotes[0],
            ObtenerLoteReclamacionPorFiltroQuery => lotes[Math.Min(llamadasLote++, lotes.Length - 1)],
            EnviarReclamacionCommand cmd => alEnviar?.Invoke(peticion) ?? Result.Exito(new EnvioReclamacionResultado(cmd.DocumentoIds, [])),
            EnviarReclamacionEmpresaCommand cmd => alEnviar?.Invoke(peticion) ?? Result.Exito(new EnvioReclamacionResultado(cmd.DocumentoIds, [])),
            EnviarReclamacionEmpresaEmpleadoraCommand cmd => alEnviar?.Invoke(peticion) ?? Result.Exito(new EnvioReclamacionResultado(cmd.DocumentoIds, [])),
            _ => throw new NotSupportedException($"Petición no prevista en este test: {peticion.GetType().Name}.")
        });
        Services.GetRequiredService<NavigationManager>().NavigateTo("alertas");
        return (Render<Features.Alertas.Pages.Alertas>(), mediator);
    }

    private static async Task AbrirSeccionYElegirFiltro(IRenderedComponent<Features.Alertas.Pages.Alertas> cut, AmbitoAplicacion? ambito = null) =>
        await await PulsarContinuar(cut, ambito);

    /// <summary>
    /// Devuelve el clic en «Continuar» SIN esperarlo: su manejador espera la
    /// carga del lote, y si esa carga es un TaskCompletionSource pendiente,
    /// esperar aquí bloquearía el test para siempre.
    /// </summary>
    private static async Task<Task> PulsarContinuar(IRenderedComponent<Features.Alertas.Pages.Alertas> cut, AmbitoAplicacion? ambito = null)
    {
        if (cut.FindAll(".selector-lote-documental").Count == 0)
            await cut.FindAll(".seccion-colapsable-cabecera").Single(b => !b.TextContent.Contains("¿De dónde sale esta lista?")).ClickAsync(new MouseEventArgs());

        if (ambito is { } a)
            await cut.Find(".selector-lote-documental select").ChangeAsync(new ChangeEventArgs { Value = a.ToString() });

        return cut.FindAll(".selector-lote-acciones button").Single(b => b.TextContent.Trim() == "Continuar").ClickAsync(new MouseEventArgs());
    }

    private static IElement BotonEnviarDeTarjeta(IRenderedComponent<Features.Alertas.Pages.Alertas> cut) =>
        cut.FindAll(".tarjeta-acciones button").Single(b => b.TextContent.Trim().StartsWith("Enviar reclamación"));

    private static IElement BotonDelDialogo(IRenderedComponent<Features.Alertas.Pages.Alertas> cut, string texto) =>
        cut.FindAll(".modal-pie button").Single(b => b.TextContent.Trim() == texto);

    [Fact]
    public async Task Enviar_reclamacion_no_envia_nada_y_pide_confirmacion_diciendo_a_quien()
    {
        var (cut, mediator) = RenderizarConLote(lotes: [[LoteCliente()]]);
        await AbrirSeccionYElegirFiltro(cut);

        await BotonEnviarDeTarjeta(cut).ClickAsync(new MouseEventArgs());

        mediator.Enviados.OfType<EnviarReclamacionCommand>().Should().BeEmpty(
            "reclamar escribe a terceros: no puede salir de un solo clic");
        cut.Find("[role=dialog] h2").TextContent.Should().Contain("Refrielectric S.A.");
        cut.Find("[role=dialog]").TextContent.Should()
            .Contain("2 documento(s)").And.Contain("Carmen Ruiz").And.Contain("Ignacio Vera");
    }

    /// <summary>
    /// La línea «Última reclamación» tiene lógica de texto propia (hoy, un
    /// día en singular, varios en plural, nunca) que sale de recursos
    /// distintos: una clave cambiada o un plural cruzado se vería aquí.
    /// </summary>
    [Theory]
    [InlineData(null, "Nunca reclamado.")]
    [InlineData(0, "Última reclamación: hoy.")]
    [InlineData(1, "Última reclamación: hace 1 día.")]
    [InlineData(5, "Última reclamación: hace 5 días.")]
    public async Task La_ultima_reclamacion_se_dice_en_dias_con_singular_y_plural(int? diasAtras, string esperado)
    {
        // Doce horas de margen: los días se cuentan truncando, y así el test
        // no depende de cuánto tarde en llegar a pintar.
        var lote = LoteCliente() with
        {
            UltimaReclamacionFechaUtc = diasAtras is { } d ? DateTime.UtcNow.AddDays(-d).AddHours(-12) : null
        };
        var (cut, _) = RenderizarConLote(lotes: [[lote]]);
        await AbrirSeccionYElegirFiltro(cut);

        cut.Find(".alertas-lote-ultima").TextContent.Trim().Should().Be(esperado);
    }

    /// <summary>
    /// Defecto C4 del piloto Outbound (2026-10-08), tercera aparición del mismo enlace: con el
    /// módulo de Comunicaciones apagado (<c>Comunicaciones:Activo</c>) /comunicaciones redirige a
    /// «no encontrado», así que el enlace no se ofrece, igual que el menú oculta su entrada.
    /// </summary>
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task El_enlace_a_Comunicaciones_solo_se_ofrece_con_el_modulo_activo(bool activo, int esperados)
    {
        Services.Configure<ComunicacionesOptions>(o => o.Activo = activo);
        var lote = LoteCliente() with
        {
            UltimaReclamacionFechaUtc = DateTime.UtcNow.AddDays(-3),
            UltimaReclamacionConversacionId = Guid.NewGuid()
        };
        var (cut, _) = RenderizarConLote(lotes: [[lote]]);
        await AbrirSeccionYElegirFiltro(cut);

        cut.Find(".alertas-lote-ultima").TextContent.Should().Contain(
            "Última reclamación", "control: el lote con reclamación previa está pintado");
        cut.FindAll("a")
            .Count(a => (a.GetAttribute("href") ?? string.Empty).StartsWith("/comunicaciones?cliente=", StringComparison.Ordinal))
            .Should().Be(esperados);
    }

    [Fact]
    public async Task Cancelar_la_confirmacion_no_envia_nada()
    {
        var (cut, mediator) = RenderizarConLote(lotes: [[LoteCliente()]]);
        await AbrirSeccionYElegirFiltro(cut);

        await BotonEnviarDeTarjeta(cut).ClickAsync(new MouseEventArgs());
        await BotonDelDialogo(cut, "Cancelar").ClickAsync(new MouseEventArgs());

        mediator.Enviados.OfType<EnviarReclamacionCommand>().Should().BeEmpty();
        cut.FindAll("[role=dialog]").Should().BeEmpty();
    }

    /// <summary>
    /// El efecto, no el camino: se desmarca un documento y un contacto, y lo
    /// que llega al mediador es exactamente lo que quedó marcado, una sola vez.
    /// Después la tarjeta tiene que enseñar el lote nuevo, no el viejo.
    /// </summary>
    [Fact]
    public async Task Confirmar_envia_una_vez_lo_marcado_y_recarga_el_lote()
    {
        var inicial = LoteCliente();
        var (cut, mediator) = RenderizarConLote(lotes:
        [
            [inicial with
            {
                Destinatarios = [.. inicial.Destinatarios!.Select(d => d.ContactoId == ContactoCarmen
                    ? d with { Idioma = IdiomaPreferido.Catalan } : d)]
            }],
            [LoteCliente(nombre: "Refrielectric S.A. (recargado)", documentos: [DocumentoB])]
        ]);
        await AbrirSeccionYElegirFiltro(cut);

        await cut.Find("input[aria-label='Incluir Formación PRL en la reclamación']").ChangeAsync(new ChangeEventArgs { Value = false });
        await cut.FindAll(".reclamacion-destinatarios input[type=checkbox]")[1].ChangeAsync(new ChangeEventArgs { Value = false });
        await BotonEnviarDeTarjeta(cut).ClickAsync(new MouseEventArgs());
        await BotonDelDialogo(cut, "Enviar reclamación").ClickAsync(new MouseEventArgs());

        var enviado = mediator.Enviados.OfType<EnviarReclamacionCommand>().Should().ContainSingle().Subject;
        enviado.ClienteId.Should().Be(ClienteId);
        enviado.DocumentoIds.Should().Equal([DocumentoB], "Formación PRL se desmarcó");
        enviado.ContactoIdsSeleccionados.Should().Equal([ContactoCarmen], "Ignacio Vera se desmarcó");
        enviado.CentroId.Should().BeNull();
        enviado.CorreosConfirmados.Should().Equal("carmen.ruiz@refrielectric.es");
        enviado.IdiomaConfirmado.Should().Be(IdiomaPreferido.Catalan, "el contacto desmarcado no decide el idioma");

        mediator.Enviados.OfType<ObtenerLoteReclamacionPorFiltroQuery>().Select(q => q.Filtro.TipoDocumentoIds.Count)
            .Should().Equal(0, 1, 0);
        cut.WaitForAssertion(() => cut.Find(".tarjeta-titulo").TextContent.Should().Be("Refrielectric S.A. (recargado)"));
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle(m => m.Tono == TonoToast.Exito);
    }

    [Fact]
    public async Task Un_lote_de_empresa_se_envia_con_el_comando_de_empresa()
    {
        var (cut, mediator) = RenderizarConLote(lotes: [[LoteEmpresa("Montajes Ebro S.L.")]]);
        await AbrirSeccionYElegirFiltro(cut, AmbitoAplicacion.Empresa);

        await BotonEnviarDeTarjeta(cut).ClickAsync(new MouseEventArgs());
        await BotonDelDialogo(cut, "Enviar reclamación").ClickAsync(new MouseEventArgs());

        mediator.Enviados.OfType<ObtenerLoteReclamacionPorFiltroQuery>().Select(q => q.Filtro.Ambito)
            .Should().NotBeEmpty().And.OnlyContain(a => a == AmbitoAplicacion.Empresa,
                "la pantalla tiene que pedir el lote del ámbito elegido, también al recargar tras enviar");
        mediator.Enviados.OfType<EnviarReclamacionCommand>().Should().BeEmpty();
        var enviado = mediator.Enviados.OfType<EnviarReclamacionEmpresaCommand>().Should().ContainSingle().Subject;
        enviado.EmpresaId.Should().Be(EmpresaId);
        enviado.DocumentoIds.Should().Equal([DocumentoA]);
        enviado.ContactoIdsSeleccionados.Should().Equal([ContactoCarmen]);
    }

    // ---------------------------------------------------------------- Empresa empleadora (decisión del 2026-10-18)

    private static readonly Guid DelegacionSevilla = Guid.NewGuid();

    private static LoteReclamacionAgrupadoDto LoteDeEmpresaEmpleadora(
        Guid? delegacionId, string? delegacion, Guid documento, bool conContacto = true) => new(
        EmpresaId, "Contratista SL", AmbitoAplicacion.Trabajador, UltimaReclamacionFechaUtc: DateTime.UtcNow.AddDays(-3),
        [new DocumentoReclamableDto(documento, Guid.NewGuid(), "Ana Pérez", Guid.NewGuid(), "Ficha de riesgos", new DateOnly(2026, 8, 30), EstadoDocumento.Vencido)],
        UltimaReclamacionConversacionId: Guid.NewGuid(),
        conContacto ? [new DestinatarioAgendaDto(delegacionId ?? ContactoCarmen, "Marta Sevilla", "sevilla@contratista.example", ["Contacto de reclamación"])] : [],
        EmpresaEmpleadora: new DestinoEmpresaEmpleadoraDto(delegacionId, delegacion));

    [Fact]
    public async Task Alertas_pide_los_lotes_de_Trabajador_reagrupados_por_Empresa_empleadora()
    {
        var (cut, mediator) = RenderizarConLote(lotes: [[LoteCliente()]]);
        await AbrirSeccionYElegirFiltro(cut);

        mediator.Enviados.OfType<ObtenerLoteReclamacionPorFiltroQuery>().Should().ContainSingle()
            .Which.PorEmpresaEmpleadora.Should().BeTrue("lo de un Trabajador de Empresa se reclama a la Empresa y no al Cliente");
    }

    [Fact]
    public async Task Un_lote_de_Delegacion_dice_a_quien_va_y_se_envia_con_el_comando_de_la_Empresa_empleadora()
    {
        var (cut, mediator) = RenderizarConLote(lotes: [[LoteDeEmpresaEmpleadora(DelegacionSevilla, "Sevilla", DocumentoA)]]);
        await AbrirSeccionYElegirFiltro(cut);

        cut.Markup.Should().Contain("Se reclama a la Delegación Sevilla, a su contacto de reclamación.");
        cut.FindAll("a").Should().NotContain(a => (a.GetAttribute("href") ?? string.Empty).StartsWith("/comunicaciones?cliente=", StringComparison.Ordinal),
            "el titular de este lote es una Empresa y el filtro de Comunicaciones es por Cliente");
        await BotonEnviarDeTarjeta(cut).ClickAsync(new MouseEventArgs());
        await BotonDelDialogo(cut, "Enviar reclamación").ClickAsync(new MouseEventArgs());

        mediator.Enviados.OfType<EnviarReclamacionCommand>().Should().BeEmpty();
        mediator.Enviados.OfType<EnviarReclamacionEmpresaCommand>().Should().BeEmpty();
        var enviado = mediator.Enviados.OfType<EnviarReclamacionEmpresaEmpleadoraCommand>().Should().ContainSingle().Subject;
        enviado.EmpresaId.Should().Be(EmpresaId);
        enviado.DelegacionEmpresaId.Should().Be(DelegacionSevilla);
        enviado.DocumentoIds.Should().Equal([DocumentoA]);
        enviado.ContactoIdsSeleccionados.Should().Equal([DelegacionSevilla]);
    }

    [Fact]
    public async Task Los_lotes_de_la_Delegacion_y_de_la_agenda_de_la_misma_Empresa_se_envian_por_separado()
    {
        var (cut, mediator) = RenderizarConLote(lotes:
            [[LoteDeEmpresaEmpleadora(DelegacionSevilla, "Sevilla", DocumentoA), LoteDeEmpresaEmpleadora(null, null, DocumentoB)]]);
        await AbrirSeccionYElegirFiltro(cut);

        cut.FindAll(".tarjeta-reclamacion").Should().HaveCount(2);
        cut.FindAll(".tarjeta-acciones button").Where(b => b.TextContent.Trim().StartsWith("Enviar reclamación"))
            .Should().HaveCount(2);

        await cut.FindAll(".tarjeta-acciones button").Last(b => b.TextContent.Trim().StartsWith("Enviar reclamación")).ClickAsync(new MouseEventArgs());
        await BotonDelDialogo(cut, "Enviar reclamación").ClickAsync(new MouseEventArgs());

        var enviado = mediator.Enviados.OfType<EnviarReclamacionEmpresaEmpleadoraCommand>().Should().ContainSingle().Subject;
        enviado.DelegacionEmpresaId.Should().BeNull("se envió la tarjeta de la agenda de la Empresa");
        enviado.DocumentoIds.Should().Equal([DocumentoB], "cada tarjeta lleva su propia selección");
    }

    [Fact]
    public async Task Un_lote_de_Delegacion_sin_contacto_visible_lo_dice_y_no_ofrece_anadir_contacto()
    {
        var (cut, _) = RenderizarConLote(lotes: [[LoteDeEmpresaEmpleadora(DelegacionSevilla, "Sevilla", DocumentoA, conContacto: false)]]);
        await AbrirSeccionYElegirFiltro(cut);

        cut.Markup.Should().Contain("No puedes ver el contacto de reclamación de esta Delegación");
        cut.FindAll("button").Where(b => b.TextContent.Contains("Añadir contacto")).Should().BeEmpty();
    }

    [Fact]
    public async Task Si_el_envio_falla_avisa_deja_el_dialogo_abierto_y_no_recarga()
    {
        var (cut, mediator) = RenderizarConLote(
            alEnviar: _ => Result.Fallo<EnvioReclamacionResultado>(Error.Crear("Reclamacion.SinDestinatarios", "Ningún contacto válido en la agenda.")),
            lotes: [[LoteCliente()]]);
        await AbrirSeccionYElegirFiltro(cut);

        await BotonEnviarDeTarjeta(cut).ClickAsync(new MouseEventArgs());
        await BotonDelDialogo(cut, "Enviar reclamación").ClickAsync(new MouseEventArgs());

        mediator.Enviados.OfType<EnviarReclamacionCommand>().Should().ContainSingle();
        Services.GetRequiredService<ToastService>().Mensajes.Should()
            .ContainSingle(m => m.Tono == TonoToast.Error && m.Mensaje == "Ningún contacto válido en la agenda.");
        cut.FindAll("[role=dialog]").Should().ContainSingle("tras un fallo el diálogo sigue ahí para reintentar o cancelar");
        mediator.Enviados.OfType<ObtenerLoteReclamacionPorFiltroQuery>().Should().ContainSingle("nada cambió: no hay que recargar");
    }

    [Fact]
    public async Task Tras_el_parcial_solo_se_confirma_y_reintenta_el_destino_fallido()
    {
        const string entregado = "carmen.ruiz@refrielectric.es";
        const string fallido = "rrhh@refrielectric.es";
        var intentos = 0;
        var lote = LoteCliente();
        IReadOnlyList<LoteReclamacionAgrupadoDto>[] respuestas = [[lote]];
        var (cut, mediator) = RenderizarConLote(
            alEnviar: _ => ++intentos == 1
                ? new EntregaParcialReclamacion(Error.Crear(RegistroEnvioReclamacionService.CodigoEnvioParcial, "Parcial"), [entregado], [fallido])
                : Result.Exito(new EnvioReclamacionResultado([DocumentoA, DocumentoB], [fallido])),
            lotes: respuestas);
        await AbrirSeccionYElegirFiltro(cut);
        await BotonEnviarDeTarjeta(cut).ClickAsync(new MouseEventArgs());
        await BotonDelDialogo(cut, "Enviar reclamación").ClickAsync(new MouseEventArgs());

        cut.FindAll("[role=dialog]").Should().BeEmpty();
        Services.GetRequiredService<ToastService>().Mensajes.Single().Mensaje.Should().Contain(entregado).And.Contain(fallido);
        var contactos = cut.FindAll(".reclamacion-destinatarios input[type=checkbox]");
        contactos[0].HasAttribute("checked").Should().BeFalse();
        contactos[1].HasAttribute("checked").Should().BeTrue();
        respuestas[0] = [lote with { Destinatarios = [lote.Destinatarios![1]] }];
        await cut.Find("input[aria-label='Incluir Formación PRL en la reclamación']").ChangeAsync(new ChangeEventArgs { Value = false });
        cut.FindAll(".reclamacion-destinatarios input[type=checkbox]").Should().ContainSingle();
        respuestas[0] = [lote];
        await cut.Find("input[aria-label='Incluir Formación PRL en la reclamación']").ChangeAsync(new ChangeEventArgs { Value = true });
        cut.FindAll(".reclamacion-destinatarios input[type=checkbox]")[0].HasAttribute("checked").Should().BeFalse();
        await BotonEnviarDeTarjeta(cut).ClickAsync(new MouseEventArgs());
        cut.Find("[role=dialog]").TextContent.Should().Contain(fallido).And.NotContain(entregado);
        await BotonDelDialogo(cut, "Enviar reclamación").ClickAsync(new MouseEventArgs());
        var reintento = mediator.Enviados.OfType<EnviarReclamacionCommand>().Last();
        reintento.ContactoIdsSeleccionados.Should().Equal(ContactoIgnacio);
        reintento.CorreosConfirmados.Should().Equal(fallido);
    }

    [Fact]
    public async Task Un_fallo_de_registro_cierra_la_confirmacion_y_conserva_el_aviso_del_servicio()
    {
        const string aviso = "Comprueba el historial antes de repetir.";
        var (cut, mediator) = RenderizarConLote(
            alEnviar: _ => Result.Fallo<EnvioReclamacionResultado>(Error.Crear(RegistroEnvioReclamacionService.CodigoRegistroFallido, aviso)),
            lotes: [[LoteCliente()]]);
        await AbrirSeccionYElegirFiltro(cut);
        await BotonEnviarDeTarjeta(cut).ClickAsync(new MouseEventArgs());
        await BotonDelDialogo(cut, "Enviar reclamación").ClickAsync(new MouseEventArgs());

        cut.FindAll("[role=dialog]").Should().BeEmpty();
        Services.GetRequiredService<ToastService>().Mensajes.Single().Mensaje.Should().Be(aviso);
        mediator.Enviados.OfType<EnviarReclamacionCommand>().Should().ContainSingle();
    }

    // ---------------------------------------------------------------- Carrera

    /// <summary>
    /// Se pide el lote de un filtro, el usuario lo abandona antes de que llegue
    /// y pide otro. Si la primera respuesta llega después de la segunda, no
    /// puede pintarse: pondría bajo el filtro nuevo las tarjetas del viejo, y
    /// «Enviar» reclamaría esos documentos.
    /// </summary>
    [Fact]
    public async Task Una_revision_de_agenda_bloquea_los_contactos_y_su_error_tardio_respeta_el_filtro_nuevo()
    {
        var revision = new TaskCompletionSource<IReadOnlyList<LoteReclamacionAgrupadoDto>>();
        Registrar(peticion => RespuestaDeSelector(peticion) ?? peticion switch
        {
            ObtenerAlertasQuery => (object)Array.Empty<AlertaDto>(),
            ObtenerSugerenciasPreventivasQuery => (IReadOnlyList<SugerenciaPreventivaDto>)[],
            ObtenerLoteReclamacionPorFiltroQuery { Filtro.TipoDocumentoIds.Count: > 0 } => revision.Task,
            ObtenerLoteReclamacionPorFiltroQuery { Filtro.Ambito: AmbitoAplicacion.Empresa } =>
                (IReadOnlyList<LoteReclamacionAgrupadoDto>)[LoteEmpresa("Montajes Ebro S.L.")],
            ObtenerLoteReclamacionPorFiltroQuery => (IReadOnlyList<LoteReclamacionAgrupadoDto>)[LoteCliente()],
            _ => throw new NotSupportedException(peticion.GetType().Name)
        });
        Services.GetRequiredService<NavigationManager>().NavigateTo("alertas");
        var cut = Render<Features.Alertas.Pages.Alertas>();
        await AbrirSeccionYElegirFiltro(cut);
        var cambio = cut.Find("input[aria-label='Incluir Formación PRL en la reclamación']").ChangeAsync(new ChangeEventArgs { Value = false });
        cut.WaitForAssertion(() => cut.FindAll(".reclamacion-destinatarios input[type=checkbox]")
            .Should().HaveCount(2).And.OnlyContain(c => c.HasAttribute("disabled")));
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "← Elegir otro filtro").ClickAsync(new MouseEventArgs());
        await AbrirSeccionYElegirFiltro(cut, AmbitoAplicacion.Empresa);
        await cut.InvokeAsync(() => revision.SetException(new InvalidOperationException("Agenda anterior")));
        await cambio;

        cut.FindAll(".tarjeta-titulo").Select(t => t.TextContent).Should().Equal(["Montajes Ebro S.L."]);
    }

    [Fact]
    public async Task Una_respuesta_de_lote_que_llega_tarde_no_pisa_la_del_filtro_vigente()
    {
        var pendientes = new List<TaskCompletionSource<IReadOnlyList<LoteReclamacionAgrupadoDto>>>();
        var mediator = Registrar(peticion => RespuestaDeSelector(peticion) ?? peticion switch
        {
            ObtenerAlertasQuery => (object)Array.Empty<AlertaDto>(),
            ObtenerSugerenciasPreventivasQuery => (IReadOnlyList<SugerenciaPreventivaDto>)[],
            ObtenerLoteReclamacionPorFiltroQuery => Pendiente(),
            _ => throw new NotSupportedException($"Petición no prevista en este test: {peticion.GetType().Name}.")
        });
        Services.GetRequiredService<NavigationManager>().NavigateTo("alertas");
        var cut = Render<Features.Alertas.Pages.Alertas>();

        var primera = await PulsarContinuar(cut);                              // 1.ª: Trabajador, queda en vuelo
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "← Elegir otro filtro").ClickAsync(new MouseEventArgs());
        var segunda = await PulsarContinuar(cut, AmbitoAplicacion.Empresa);    // 2.ª: Empresa, queda en vuelo

        mediator.Enviados.OfType<ObtenerLoteReclamacionPorFiltroQuery>().Select(q => q.Filtro.Ambito)
            .Should().Equal([AmbitoAplicacion.Trabajador, AmbitoAplicacion.Empresa], "es el punto de partida del caso");

        await cut.InvokeAsync(() => pendientes[1].SetResult([LoteEmpresa("Montajes Ebro S.L.")]));
        await segunda;
        cut.Find(".tarjeta-titulo").TextContent.Should().Be("Montajes Ebro S.L.");

        // La tardía se resuelve y se ESPERA a que su manejador termine: sin
        // eso, una aserción de ausencia podría pasar solo porque la escritura
        // tardía aún no había ocurrido.
        await cut.InvokeAsync(() => pendientes[0].SetResult([LoteCliente("Refrielectric S.A.")]));
        await primera;

        cut.FindAll(".tarjeta-titulo").Select(t => t.TextContent).Should().Equal(["Montajes Ebro S.L."],
            "la respuesta del filtro abandonado llegó tarde y no puede sustituir a la vigente");

        Task<IReadOnlyList<LoteReclamacionAgrupadoDto>> Pendiente()
        {
            var tcs = new TaskCompletionSource<IReadOnlyList<LoteReclamacionAgrupadoDto>>();
            pendientes.Add(tcs);
            return tcs.Task;
        }
    }
}
