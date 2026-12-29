using CaeManager.Application.Common;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Comunicaciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Integraciones;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.Application.Tests.Integraciones;

/// <summary>
/// Issue #2124: la recuperación del hueco de correo lista la carpeta Inbox desde la marca, pide cada página desde el
/// cursor que dejó la anterior (nunca sigue la continuación posicional de Graph), guarda el cursor con cada página y solo
/// limpia la marca tras una lectura completa e ingerida.
/// </summary>
public class RecuperacionHuecoCorreoServiceTests
{
    private sealed class DescarteContado : IDescarteCambiosPendientes
    {
        public int Veces { get; private set; }

        public void DescartarCambiosPendientes() => Veces++;
    }

    private sealed class Escenario
    {
        public DateTime Marca { get; }
        public ConexionIntegracion Conexion { get; }
        public ConexionIntegracionRepositorioFalso Conexiones { get; } = new();
        public EventoWebhookRepositorioFalso Eventos { get; } = new();
        public SuscripcionWebhookRepositorioFalso Suscripciones { get; } = new();
        public ConversacionRepositorioFalso Conversaciones { get; } = new();
        public Microsoft365GraphClientFalso Graph { get; } = new();
        public UnitOfWorkFalso UnitOfWork { get; } = new();
        public CerrojoVerificacionBuzonFalso Cerrojo { get; } = new();
        public DescarteContado Descarte { get; } = new();

        public Escenario(TimeSpan antiguedadMarca)
        {
            Conexion = ConexionIntegracion.CrearBuzonCompartido(
                "cae@operador.test", "Buzón CAE", Guid.NewGuid().ToString(), Guid.NewGuid()).Verificada();
            Marca = DateTime.UtcNow - antiguedadMarca;
            Conexion.RegistrarNotificacionDescartada(Marca + ConexionIntegracion.RetrasoMaximoNotificacion);
            Conexiones.Agregar(Conexion);
            Suscripciones.Agregar(new SuscripcionWebhook(Conexion.Id, "sub-1", "estado", DateTime.UtcNow.AddDays(2)));
        }

        public RecuperacionHuecoCorreoService Servicio(ILogger<RecuperacionHuecoCorreoService>? logger = null) =>
            new(Conexiones, Eventos, Conversaciones, Suscripciones, Graph,
                new AccesoGraphService(new CredencialIntegracionRepositorioFalso(), Graph), UnitOfWork, Cerrojo, Descarte,
                logger ?? NullLogger<RecuperacionHuecoCorreoService>.Instance);

        public Task<ResultadoRecuperacionHueco> PasadaAsync(CancellationToken cancellationToken = default) =>
            Servicio().RecuperarConexionAsync(Conexion.Id, cancellationToken);

        public void Pagina(bool hayMas, params MensajeRecibidoGraphDto[] mensajes) =>
            Graph.PaginasRecibidos.Add(Result.Exito(new PaginaMensajesRecibidosGraphDto(mensajes, hayMas)));

        public MensajeRecibidoGraphDto Mensaje(string id, int minutosTrasLaMarca) => new(id, Marca.AddMinutes(minutosTrasLaMarca));

        public IEnumerable<DateTime> DesdePedidos => Graph.ListadosRecibidosPedidos.Select(l => l.DesdeUtc);

        public void IngerirTodo()
        {
            foreach (var evento in Eventos.Eventos.Where(e => e.Estado == EstadoEventoWebhook.Pendiente))
            {
                evento.MarcarEnProceso();
                evento.MarcarProcesado();
            }
        }
    }

    [Fact]
    public async Task Cada_pagina_se_pide_desde_el_cursor_que_dejo_la_anterior_y_la_marca_se_limpia_solo_tras_ingerir()
    {
        var escenario = new Escenario(TimeSpan.FromHours(3));
        escenario.Pagina(hayMas: true, escenario.Mensaje("m1", 10), escenario.Mensaje("m2", 20));
        escenario.Pagina(hayMas: false, escenario.Mensaje("m2", 20), escenario.Mensaje("m3", 30));

        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.PendienteIngesta);

        escenario.DesdePedidos.Should().Equal(
            [escenario.Marca, escenario.Marca.AddMinutes(20)], "la primera desde la marca y la segunda desde el cursor, sin continuación");
        escenario.Eventos.Eventos.Should().HaveCount(2).And.OnlyContain(e => e.EsRecuperacionHueco);
        escenario.Eventos.Eventos.Select(e => e.PayloadCrudo).Should().Equal("recuperacion:m1,m2", "recuperacion:m3");
        escenario.Eventos.Eventos.Select(e => e.CubreDesdeUtc).Should().Equal(escenario.Marca.AddMinutes(10), escenario.Marca.AddMinutes(30));
        escenario.Conexion.HuecoPendienteDesdeUtc.Should().Be(escenario.Marca, "lo leído aún no se ha ingerido");
        escenario.Conexion.RecuperacionHuecoListadoCompleto.Should().BeTrue();

        escenario.IngerirTodo();

        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.Limpiada);
        escenario.Conexion.HuecoPendienteDesdeUtc.Should().BeNull();
        escenario.Conexion.RecuperacionHuecoEnCurso.Should().BeFalse();
        escenario.Graph.ListadosRecibidosPedidos.Should().HaveCount(2, "con el listado completo no se vuelve a listar");
    }

    [Fact]
    public async Task Los_empates_del_segundo_del_cursor_se_deduplican_por_id_y_no_se_encolan_dos_veces()
    {
        var escenario = new Escenario(TimeSpan.FromHours(3));
        // Página 1: el cursor queda en el minuto 20, con b y c empatados en ese segundo.
        escenario.Pagina(hayMas: true, escenario.Mensaje("a", 10), escenario.Mensaje("b", 20), escenario.Mensaje("c", 20));
        // Página 2, pedida con ge 20: repite b y c y trae d, del mismo segundo, y e, que avanza.
        escenario.Pagina(hayMas: true, escenario.Mensaje("b", 20), escenario.Mensaje("c", 20), escenario.Mensaje("d", 20), escenario.Mensaje("e", 25));
        // Página 3: solo repeticiones del segundo del cursor (e) y el final.
        escenario.Pagina(hayMas: false, escenario.Mensaje("e", 25));

        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.PendienteIngesta);

        escenario.DesdePedidos.Should().Equal(escenario.Marca, escenario.Marca.AddMinutes(20), escenario.Marca.AddMinutes(25));
        escenario.Eventos.Eventos.Select(e => e.PayloadCrudo).Should().Equal(
            ["recuperacion:a,b,c", "recuperacion:d,e"], "cada Id se encola una sola vez en la pasada; una página solo de repeticiones no encola nada");
        escenario.Conexion.RecuperacionHuecoListadoCompleto.Should().BeTrue();
    }

    /// <summary>
    /// Ronda 5 de la revisión de #2124: un Id ya ingerido en la conexión no se vuelve a encolar. Sin este salto, cada
    /// reinicio tras un descarte creaba eventos para todo lo ya ingerido.
    /// </summary>
    [Fact]
    public async Task Un_id_ya_ingerido_en_la_conexion_no_se_vuelve_a_encolar()
    {
        var escenario = new Escenario(TimeSpan.FromHours(3));
        var conversacion = new Conversacion("Duda sobre CAE");
        conversacion.AsociarConexion(escenario.Conexion.Id, "hilo-1");
        conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "cliente@ejemplo.com", "<p>ya estaba</p>", mensajeExternoId: "a");
        escenario.Conversaciones.Agregar(conversacion);
        var otraConexion = new Conversacion("Otro buzón");
        otraConexion.AsociarConexion(Guid.NewGuid(), "hilo-2");
        otraConexion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "cliente@ejemplo.com", "<p>otro</p>", mensajeExternoId: "b");
        escenario.Conversaciones.Agregar(otraConexion);
        escenario.Pagina(hayMas: false, escenario.Mensaje("a", 10), escenario.Mensaje("b", 11), escenario.Mensaje("c", 12));

        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.PendienteIngesta);

        escenario.Eventos.Eventos.Select(e => e.PayloadCrudo).Should().Equal(
            ["recuperacion:b,c"], "a ya está en esta conexión; b solo está en otra conexión y se encola");
        escenario.Conexion.RecuperacionHuecoListadoCompleto.Should().BeTrue("el salto no cambia el avance del listado");
    }

    /// <summary>
    /// Ronda 5 de la revisión de #2124: un Id que ya está en un evento de recuperación Pendiente o Procesando (aquí, de una
    /// recuperación anulada) no se vuelve a encolar; uno de un evento terminado, descartado o retenido, sí. La marca sigue sin
    /// limpiarse mientras ese evento esté sin ingerir.
    /// </summary>
    [Fact]
    public async Task Un_id_en_un_evento_de_recuperacion_pendiente_o_procesando_no_se_vuelve_a_encolar()
    {
        var escenario = new Escenario(TimeSpan.FromHours(3));
        var pendiente = EventoWebhook.CrearRecuperacion(escenario.Conexion.Id, "recuperacion:a", escenario.Marca);
        var procesando = EventoWebhook.CrearRecuperacion(escenario.Conexion.Id, "recuperacion:b", escenario.Marca);
        procesando.MarcarEnProceso();
        var procesado = EventoWebhook.CrearRecuperacion(escenario.Conexion.Id, "recuperacion:c", escenario.Marca);
        procesado.MarcarEnProceso();
        procesado.MarcarProcesado();
        var deOtraConexion = EventoWebhook.CrearRecuperacion(Guid.NewGuid(), "recuperacion:d", escenario.Marca);
        // Límite declarado: lo de un evento descartado se vuelve a encolar (saltarlo dejaría limpiar la marca sin él).
        var descartado = EventoWebhook.CrearRecuperacion(escenario.Conexion.Id, "recuperacion:e", escenario.Marca);
        for (var intento = 0; intento < EventoWebhook.MaximoIntentos; intento++)
        {
            descartado.MarcarEnProceso();
            descartado.RegistrarFallo("Graph no devuelve el mensaje");
        }

        var retenido = EventoWebhook.CrearRecuperacion(escenario.Conexion.Id, "recuperacion:f", escenario.Marca);
        retenido.EsperarVerificacion("sin verificar", retenido.FechaRecepcionUtc + EventoWebhook.TopeEsperaVerificacion);
        descartado.Estado.Should().Be(EstadoEventoWebhook.DescartadoDefinitivo, "control");
        retenido.Estado.Should().Be(EstadoEventoWebhook.Retenido, "control");
        EventoWebhook[] sembrados = [pendiente, procesando, procesado, deOtraConexion, descartado, retenido];
        escenario.Eventos.Eventos.AddRange(sembrados);
        escenario.Pagina(hayMas: false,
            escenario.Mensaje("a", 10), escenario.Mensaje("b", 11), escenario.Mensaje("c", 12), escenario.Mensaje("d", 13),
            escenario.Mensaje("e", 14), escenario.Mensaje("f", 15));

        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.PendienteIngesta, "a, b y f siguen sin ingerir");

        escenario.Eventos.Eventos.Except(sembrados).Select(e => e.PayloadCrudo)
            .Should().Equal(["recuperacion:c,d,e,f"],
                "a y b ya están en un evento en curso de esta conexión; los de un evento terminado, descartado o retenido se vuelven a encolar");
        escenario.Conexion.HuecoPendienteDesdeUtc.Should().Be(escenario.Marca);
    }

    [Fact]
    public async Task Un_id_repetido_dentro_de_la_misma_pagina_se_encola_una_vez()
    {
        var escenario = new Escenario(TimeSpan.FromHours(3));
        escenario.Pagina(hayMas: false, escenario.Mensaje("a", 10), escenario.Mensaje("a", 10), escenario.Mensaje("b", 11));

        await escenario.PasadaAsync();

        escenario.Eventos.Eventos.Select(e => e.PayloadCrudo).Should().Equal("recuperacion:a,b");
    }

    /// <summary>
    /// Issue #2263: un segundo con recepciones con fracción no se puede recorrer por Id (<c>eq</c> el segundo no las
    /// encontraría). La marca del escenario lleva fracción, y con ella todos sus mensajes: sigue atascando.
    /// </summary>
    [Fact]
    public async Task Mas_de_mil_mensajes_del_mismo_segundo_con_fraccion_atascan_la_recuperacion_falla_cerrado_y_la_marca_se_queda()
    {
        var escenario = new Escenario(TimeSpan.FromHours(3));
        escenario.Marca.Ticks.Should().NotBe(ConexionIntegracion.SegundoDe(escenario.Marca).Ticks, "control: recepciones con fracción");
        var mismoSegundo = Enumerable.Range(0, 1000).Select(i => escenario.Mensaje($"s{i}", 10)).ToArray();
        escenario.Pagina(hayMas: true, escenario.Mensaje("antes", 5));
        // Una página entera (el $top del adaptador) del segundo del cursor, con más detrás.
        escenario.Pagina(hayMas: true, [escenario.Mensaje("antes", 5), .. mismoSegundo]);
        escenario.Pagina(hayMas: true, mismoSegundo);

        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.Atascada);

        escenario.DesdePedidos.Should().Equal(
            [escenario.Marca, escenario.Marca.AddMinutes(5), escenario.Marca.AddMinutes(10)],
            "la tercera petición desde el minuto 10 devuelve la misma página: no se repite en bucle");
        escenario.Conexion.RecuperacionHuecoCursorUtc.Should().Be(escenario.Marca.AddMinutes(10), "el cursor no puede pasar de ese segundo");
        escenario.Conexion.RecuperacionHuecoAtascadaEnUtc.Should().Be(ConexionIntegracion.SegundoDe(escenario.Marca.AddMinutes(10)));
        escenario.Conexion.RecuperacionHuecoListadoCompleto.Should().BeFalse();
        escenario.Conexion.HuecoPendienteDesdeUtc.Should().Be(escenario.Marca);
        escenario.Eventos.Eventos.Should().HaveCount(1 + 1000 / RecuperacionHuecoCorreoService.MaximoMensajesPorEvento,
            "la página que avanzó se encoló; la atascada no se encola");
        escenario.Graph.ListadosEnSegundoPedidos.Should().BeEmpty("con fracción no se intenta el recorrido por Id");

        // Pasadas siguientes: igual, aunque todo lo encolado se haya ingerido. La marca no se limpia nunca así.
        escenario.IngerirTodo();
        escenario.Pagina(hayMas: true, mismoSegundo);

        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.Atascada);
        escenario.DesdePedidos.Last().Should().Be(escenario.Marca.AddMinutes(10));
        escenario.Conexion.RecuperacionHuecoListadoCompleto.Should().BeFalse();
        escenario.Conexion.HuecoPendienteDesdeUtc.Should().Be(escenario.Marca);
    }

    [Fact]
    public async Task Mil_del_mismo_segundo_con_fraccion_y_mas_detras_atascan_sin_encolar_nada_en_dos_pasadas_seguidas()
    {
        var escenario = new Escenario(TimeSpan.FromHours(3));
        var mismoSegundo = Enumerable.Range(0, 1000).Select(i => escenario.Mensaje($"s{i}", 10)).ToArray();
        // Primera página, desde la marca: los 1000 del segundo T y más detrás (nextLink). Avanza el cursor a T y se encola.
        escenario.Pagina(hayMas: true, mismoSegundo);
        // Desde T, Graph devuelve otra vez los mismos 1000 con más detrás.
        escenario.Pagina(hayMas: true, mismoSegundo);

        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.Atascada);
        var encoladosTrasLaPrimera = escenario.Eventos.Eventos.Count;
        encoladosTrasLaPrimera.Should().Be(1000 / RecuperacionHuecoCorreoService.MaximoMensajesPorEvento);
        var guardados = escenario.UnitOfWork.VecesGuardado;

        escenario.Pagina(hayMas: true, mismoSegundo);
        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.Atascada);
        escenario.Pagina(hayMas: true, mismoSegundo);
        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.Atascada);

        escenario.Eventos.Eventos.Should().HaveCount(encoladosTrasLaPrimera, "dos pasadas atascadas seguidas encolan 0 eventos nuevos");
        escenario.Conexion.RecuperacionHuecoAtascadaEnUtc.Should().Be(ConexionIntegracion.SegundoDe(escenario.Marca.AddMinutes(10)));
        escenario.Conexion.HuecoPendienteDesdeUtc.Should().Be(escenario.Marca, "la marca nunca se limpia atascada");
        escenario.UnitOfWork.VecesGuardado.Should().Be(guardados + 2,
            "cada pasada guarda solo su inicio; la detención ya estaba registrada en ese segundo");
    }

    [Fact]
    public async Task Una_pagina_parcial_de_Graph_cuyo_maximo_es_el_cursor_con_fraccion_atasca_sin_encolar()
    {
        var escenario = new Escenario(TimeSpan.FromHours(3));
        escenario.Pagina(hayMas: true, escenario.Mensaje("a", 10));
        // Página parcial: dos mensajes del segundo del cursor y nextLink, sin nada posterior.
        escenario.Pagina(hayMas: true, escenario.Mensaje("a", 10), escenario.Mensaje("b", 10));

        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.Atascada);

        escenario.Eventos.Eventos.Select(e => e.PayloadCrudo).Should().Equal(["recuperacion:a"], "b, de la página atascada, no se encola");
        escenario.Conexion.RecuperacionHuecoCursorUtc.Should().Be(escenario.Marca.AddMinutes(10));
        escenario.Conexion.RecuperacionHuecoAtascadaEnUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task Una_recuperacion_detenida_sigue_en_cuanto_una_pagina_avanza_y_borra_la_detencion()
    {
        var escenario = new Escenario(TimeSpan.FromHours(3));
        escenario.Pagina(hayMas: true, escenario.Mensaje("a", 10));
        escenario.Pagina(hayMas: true, escenario.Mensaje("a", 10));
        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.Atascada);

        // Graph ya no da una página parcial: lo del segundo del cursor y lo posterior, sin más.
        escenario.Pagina(hayMas: false, escenario.Mensaje("a", 10), escenario.Mensaje("b", 10), escenario.Mensaje("c", 11));

        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.PendienteIngesta);
        escenario.Conexion.RecuperacionHuecoAtascadaEnUtc.Should().BeNull();
        escenario.Eventos.Eventos.Select(e => e.PayloadCrudo).Should().Equal(
            ["recuperacion:a", "recuperacion:b,c"], "a ya está en un evento de recuperación pendiente");
        escenario.Conexion.RecuperacionHuecoListadoCompleto.Should().BeTrue();
    }

    [Fact]
    public async Task Una_pagina_vacia_con_mas_detras_atasca_en_vez_de_completar()
    {
        var escenario = new Escenario(TimeSpan.FromHours(3));
        escenario.Pagina(hayMas: true);

        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.Atascada);

        escenario.Graph.ListadosRecibidosPedidos.Should().ContainSingle();
        escenario.Conexion.RecuperacionHuecoListadoCompleto.Should().BeFalse();
        escenario.Conexion.RecuperacionHuecoAtascadaEnUtc.Should().Be(ConexionIntegracion.SegundoDe(escenario.Marca));
        escenario.Conexion.HuecoPendienteDesdeUtc.Should().Be(escenario.Marca);
        escenario.Eventos.Eventos.Should().BeEmpty();
    }

    /// <summary>Ids del segundo exacto, con relleno para que el orden ordinal sea el numérico.</summary>
    private static MensajeRecibidoGraphDto[] DelSegundo(DateTime segundo, int cuantos) =>
        [.. Enumerable.Range(0, cuantos).Select(i => new MensajeRecibidoGraphDto($"s{i:D2}", segundo))];

    private static IEnumerable<string> IdsEncolados(Escenario escenario) =>
        escenario.Eventos.Eventos.SelectMany(e => escenario.Graph.ExtraerMensajeIdsDeNotificacion(e.PayloadCrudo)).OfType<string>();

    /// <summary>
    /// Issue #2263: un segundo con más mensajes de los que caben en una página se recorre por Id (cursor compuesto) y la
    /// recuperación sigue por fecha desde el segundo siguiente hasta completar el listado; la marca se queda, porque el
    /// recorrido por Id no está verificado contra Graph real.
    /// </summary>
    [Fact]
    public async Task Mas_de_una_pagina_del_mismo_segundo_se_recorre_por_id_y_se_encola_entero_sin_limpiar_la_marca()
    {
        var escenario = new Escenario(TimeSpan.FromHours(3));
        var segundo = ConexionIntegracion.SegundoDe(escenario.Marca.AddMinutes(10));
        var delSegundo = DelSegundo(segundo, 8);
        escenario.Graph.BuzonSimulado = [escenario.Mensaje("antes", 5), .. delSegundo, new("despues", segundo.AddSeconds(2))];
        escenario.Graph.TamanoPaginaSimulada = 3;

        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.PendienteIngesta);

        escenario.Graph.ListadosEnSegundoPedidos.Select(l => (l.SegundoUtc, l.DespuesDeId)).Should().Equal(
            [(segundo, null), (segundo, "s02"), (segundo, "s05")], "cada página del segundo se pide tras el último Id de la anterior");
        escenario.DesdePedidos.Should().Equal(
            [escenario.Marca, segundo, segundo.AddSeconds(1)], "leído el segundo entero, el listado sigue por fecha desde el siguiente");
        IdsEncolados(escenario).Should().BeEquivalentTo(
            ["antes", .. delSegundo.Select(m => m.MensajeExternoId), "despues"], o => o.WithoutStrictOrdering(),
            "cada mensaje del buzón se encola, y una sola vez");
        IdsEncolados(escenario).Should().OnlyHaveUniqueItems();
        escenario.Conexion.RecuperacionHuecoListadoCompleto.Should().BeTrue();
        escenario.Conexion.RecuperacionHuecoAtascadaEnUtc.Should().BeNull();
        escenario.Conexion.RecuperacionHuecoCursorId.Should().BeNull();

        // Revisión de Codex: el recorrido por Id no está verificado contra Graph real (comparación de Ids, recepciones con
        // fracción), así que lo leído se encola pero la marca y su aviso se quedan.
        escenario.IngerirTodo();
        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.RecorridaPorIdSinVerificar);
        escenario.Conexion.HuecoPendienteDesdeUtc.Should().Be(escenario.Marca);
        escenario.Conexion.RecuperacionHuecoRecorridaPorId.Should().BeTrue();
    }

    /// <summary>Control del anterior: el mismo buzón sin un segundo que no quepa en una página sí limpia la marca.</summary>
    [Fact]
    public async Task Sin_recorrer_ningun_segundo_por_id_la_misma_lectura_limpia_la_marca()
    {
        var escenario = new Escenario(TimeSpan.FromHours(3));
        var segundo = ConexionIntegracion.SegundoDe(escenario.Marca.AddMinutes(10));
        escenario.Graph.BuzonSimulado = [escenario.Mensaje("antes", 5), .. DelSegundo(segundo, 2), new("despues", segundo.AddSeconds(2))];
        escenario.Graph.TamanoPaginaSimulada = 3;

        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.PendienteIngesta);
        escenario.IngerirTodo();

        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.Limpiada);
        escenario.Graph.ListadosEnSegundoPedidos.Should().BeEmpty();
    }

    /// <summary>
    /// Issue #2263: el desempate se guarda con cada página. Si el tope de páginas corta la pasada a mitad del segundo, la
    /// siguiente retoma el recorrido por Id desde el último Id guardado, sin volver a empezar el segundo ni saltar nada.
    /// </summary>
    [Fact]
    public async Task Un_segundo_cortado_por_el_tope_de_la_pasada_se_retoma_por_id_en_la_siguiente()
    {
        var escenario = new Escenario(TimeSpan.FromHours(3));
        var segundo = ConexionIntegracion.SegundoDe(escenario.Marca.AddMinutes(10));
        var delSegundo = DelSegundo(segundo, 12);
        escenario.Graph.BuzonSimulado = [.. delSegundo];
        escenario.Graph.TamanoPaginaSimulada = 1;

        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.Parcial);

        escenario.Conexion.RecuperacionHuecoCursorUtc.Should().Be(segundo);
        // Página 1 por fecha (s11, avanza al segundo), página 2 sin salir de él y páginas 3 a 10 por Id: s00 a s07.
        escenario.Conexion.RecuperacionHuecoCursorId.Should().Be("s07", "el último Id encolado del recorrido por Id");
        var pedidosPrimera = escenario.Graph.ListadosEnSegundoPedidos.Count;
        var porFechaPrimera = escenario.Graph.ListadosRecibidosPedidos.Count;
        var porIdAntesDelPrimeroPorFecha = -1;
        escenario.Graph.AlListarRecibidos = indice =>
        {
            if (indice == porFechaPrimera)
                porIdAntesDelPrimeroPorFecha = escenario.Graph.ListadosEnSegundoPedidos.Count;
        };

        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.PendienteIngesta);

        porIdAntesDelPrimeroPorFecha.Should().BeGreaterThan(pedidosPrimera, "la pasada que retoma empieza por Id, sin volver a listar por fecha");
        escenario.DesdePedidos.Skip(porFechaPrimera).Should().Equal(
            [segundo, segundo.AddSeconds(1)], "al terminar el segundo lo comprueba por fecha y después sigue por el siguiente");
        escenario.Graph.ListadosEnSegundoPedidos[pedidosPrimera].DespuesDeId.Should().Be("s07", "retoma desde el desempate guardado");
        IdsEncolados(escenario).Should().BeEquivalentTo(delSegundo.Select(m => m.MensajeExternoId), o => o.WithoutStrictOrdering());
        IdsEncolados(escenario).Should().OnlyHaveUniqueItems();
        escenario.Conexion.RecuperacionHuecoListadoCompleto.Should().BeTrue();
    }

    /// <summary>
    /// Issue #2263: si al entrar en el segundo el recorrido por Id no devuelve nada (Graph guardaría la recepción con más
    /// precisión de la que devuelve), avanzar saltaría lo que el listado por fecha sí vio: falla cerrado.
    /// </summary>
    [Fact]
    public async Task Un_recorrido_por_id_vacio_al_entrar_en_el_segundo_atasca_sin_encolar()
    {
        var escenario = new Escenario(TimeSpan.FromHours(3));
        var segundo = ConexionIntegracion.SegundoDe(escenario.Marca.AddMinutes(10));
        var delSegundo = DelSegundo(segundo, 2);
        escenario.Pagina(hayMas: true, delSegundo);
        escenario.Pagina(hayMas: true, delSegundo);

        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.Atascada);

        escenario.Graph.ListadosEnSegundoPedidos.Should().ContainSingle();
        escenario.Conexion.RecuperacionHuecoAtascadaEnUtc.Should().Be(segundo);
        escenario.Conexion.RecuperacionHuecoCursorUtc.Should().Be(segundo);
        escenario.Conexion.RecuperacionHuecoListadoCompleto.Should().BeFalse();
        escenario.Conexion.HuecoPendienteDesdeUtc.Should().Be(escenario.Marca);
    }

    /// <summary>
    /// Issue #2263, revisión puente: si el recorrido por Id termina el segundo sin haber visto todo lo que el listado por
    /// fecha vio de él (Graph guardaría la recepción con más precisión de la que devuelve, y eq el segundo encontraría solo
    /// una parte), pasar al segundo siguiente saltaría el resto: falla cerrado, sin encolar ni avanzar.
    /// </summary>
    [Fact]
    public async Task Un_recorrido_por_id_que_no_ve_lo_que_vio_el_listado_por_fecha_atasca_sin_encolar_ni_avanzar()
    {
        var escenario = new Escenario(TimeSpan.FromHours(3));
        var segundo = ConexionIntegracion.SegundoDe(escenario.Marca.AddMinutes(10));
        var delSegundo = DelSegundo(segundo, 3);
        escenario.Pagina(hayMas: true, delSegundo);
        escenario.Pagina(hayMas: true, delSegundo);
        escenario.Graph.PaginasEnSegundo.Add(Result.Exito(new PaginaMensajesRecibidosGraphDto([delSegundo[0]], HayMas: false)));

        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.Atascada);

        escenario.Conexion.RecuperacionHuecoAtascadaEnUtc.Should().Be(segundo);
        escenario.Conexion.RecuperacionHuecoCursorUtc.Should().Be(segundo, "el segundo no se da por leído");
        escenario.Conexion.RecuperacionHuecoRecorridaPorId.Should().BeFalse("la página por Id no se guardó");
        IdsEncolados(escenario).Should().BeEquivalentTo(delSegundo.Select(m => m.MensajeExternoId),
            "solo la primera página por fecha, que avanzó el cursor al segundo; nada del recorrido por Id");
        escenario.Conexion.RecuperacionHuecoListadoCompleto.Should().BeFalse();
        escenario.Conexion.HuecoPendienteDesdeUtc.Should().Be(escenario.Marca);
    }

    /// <summary>
    /// Issue #2263, revisión puente (ronda 2): un Id que el recorrido por Id no devolvió y queda por debajo del desempate
    /// guardado no puede darse por recorrido en la pasada siguiente. El atasco de la comprobación vuelve el segundo a su
    /// principio, así que la pasada siguiente lo recorre entero, lo comprueba otra vez y vuelve a atascar.
    /// </summary>
    [Fact]
    public async Task Un_id_sin_ver_por_debajo_del_desempate_atasca_tambien_en_la_pasada_siguiente()
    {
        var escenario = new Escenario(TimeSpan.FromHours(3));
        var segundo = ConexionIntegracion.SegundoDe(escenario.Marca.AddMinutes(10));
        var delSegundo = DelSegundo(segundo, 5);
        MensajeRecibidoGraphDto[] porFecha = [delSegundo[1], delSegundo[2], delSegundo[3], delSegundo[4]];
        escenario.Pagina(hayMas: true, porFecha);
        escenario.Pagina(hayMas: true, porFecha);
        // El recorrido por Id no devuelve s02, que queda por debajo del desempate s03 de su primera página.
        escenario.Graph.PaginasEnSegundo.Add(Result.Exito(new PaginaMensajesRecibidosGraphDto([delSegundo[1], delSegundo[3]], HayMas: true)));
        escenario.Graph.PaginasEnSegundo.Add(Result.Exito(new PaginaMensajesRecibidosGraphDto([delSegundo[4]], HayMas: false)));

        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.Atascada);
        escenario.Conexion.RecuperacionHuecoCursorId.Should().BeNull("el segundo vuelve a su principio");
        escenario.Conexion.RecuperacionHuecoCursorUtc.Should().Be(segundo);

        escenario.Pagina(hayMas: true, porFecha);
        escenario.Graph.PaginasEnSegundo.Add(Result.Exito(new PaginaMensajesRecibidosGraphDto([delSegundo[1], delSegundo[3]], HayMas: true)));
        escenario.Graph.PaginasEnSegundo.Add(Result.Exito(new PaginaMensajesRecibidosGraphDto([delSegundo[4]], HayMas: false)));

        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.Atascada);
        escenario.Graph.ListadosEnSegundoPedidos.Select(l => l.DespuesDeId).Should().Equal(
            [null, "s03", null, "s03"], "la pasada siguiente recorre el segundo desde su principio");
        escenario.Conexion.RecuperacionHuecoAtascadaEnUtc.Should().Be(segundo);
        escenario.Conexion.RecuperacionHuecoCursorUtc.Should().Be(segundo);
        escenario.Conexion.RecuperacionHuecoListadoCompleto.Should().BeFalse();
        escenario.Conexion.HuecoPendienteDesdeUtc.Should().Be(escenario.Marca);
    }

    /// <summary>
    /// Issue #2263, revisión puente (ronda 2): al retomar de la fila, la comprobación por fecha cuenta como recorrido solo
    /// lo que no es posterior al desempate con el que la pasada empezó; un Id posterior que el recorrido no devuelve atasca.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Al_retomar_por_id_la_comprobacion_por_fecha_da_por_recorrido_solo_lo_que_no_pasa_del_desempate(bool conUnoSinVer)
    {
        var escenario = new Escenario(TimeSpan.FromHours(3));
        var segundo = ConexionIntegracion.SegundoDe(escenario.Marca.AddMinutes(10));
        var delSegundo = DelSegundo(segundo, 4);
        MensajeRecibidoGraphDto[] porFecha = [delSegundo[1], delSegundo[3]];
        escenario.Pagina(hayMas: true, porFecha);
        escenario.Pagina(hayMas: true, porFecha);
        escenario.Graph.PaginasEnSegundo.Add(Result.Exito(new PaginaMensajesRecibidosGraphDto([delSegundo[1]], HayMas: true)));
        escenario.Graph.PaginasEnSegundo.Add(Result.Fallo<PaginaMensajesRecibidosGraphDto>(
            Error.Crear(CodigosErrorMicrosoft365.Transitorio, "fallo simulado")));

        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.Interrumpida);
        escenario.Conexion.RecuperacionHuecoCursorId.Should().Be("s01", "control: la pasada siguiente retoma de la fila");

        // Al retomar: s01 es el desempate (ya recorrido), s03 lo devuelve el recorrido y s02, si está, no.
        escenario.Graph.PaginasEnSegundo.Add(Result.Exito(new PaginaMensajesRecibidosGraphDto([delSegundo[3]], HayMas: false)));
        escenario.Pagina(hayMas: true, conUnoSinVer ? [delSegundo[1], delSegundo[2], delSegundo[3]] : porFecha);

        var resultado = await escenario.PasadaAsync();

        if (conUnoSinVer)
        {
            resultado.Should().Be(ResultadoRecuperacionHueco.Atascada);
            escenario.Conexion.RecuperacionHuecoAtascadaEnUtc.Should().Be(segundo);
            escenario.Conexion.RecuperacionHuecoCursorUtc.Should().Be(segundo);
            escenario.Conexion.RecuperacionHuecoCursorId.Should().BeNull();
        }
        else
        {
            resultado.Should().Be(ResultadoRecuperacionHueco.PendienteIngesta);
            escenario.Conexion.RecuperacionHuecoAtascadaEnUtc.Should().BeNull();
            escenario.Conexion.RecuperacionHuecoCursorUtc.Should().Be(segundo.AddSeconds(1));
            escenario.Conexion.RecuperacionHuecoListadoCompleto.Should().BeTrue();
        }
    }

    /// <summary>Control del anterior: el mismo segundo, visto entero por Id, se da por leído y el listado sigue.</summary>
    [Fact]
    public async Task Un_recorrido_por_id_que_ve_todo_lo_que_vio_el_listado_por_fecha_pasa_al_segundo_siguiente()
    {
        var escenario = new Escenario(TimeSpan.FromHours(3));
        var segundo = ConexionIntegracion.SegundoDe(escenario.Marca.AddMinutes(10));
        var delSegundo = DelSegundo(segundo, 3);
        escenario.Pagina(hayMas: true, delSegundo);
        escenario.Pagina(hayMas: true, delSegundo);
        escenario.Graph.PaginasEnSegundo.Add(Result.Exito(new PaginaMensajesRecibidosGraphDto([.. delSegundo], HayMas: false)));

        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.PendienteIngesta);

        escenario.Conexion.RecuperacionHuecoAtascadaEnUtc.Should().BeNull();
        escenario.Conexion.RecuperacionHuecoCursorUtc.Should().Be(segundo.AddSeconds(1));
        escenario.Conexion.RecuperacionHuecoRecorridaPorId.Should().BeTrue();
    }

    /// <summary>
    /// Issue #2263, revisión puente: un fallo del recorrido por Id que no es de red ni transitorio (Graph rechaza el filtro
    /// id gt, o el adaptador da la página por ilegible) deja la recuperación detenida en el segundo, para que Conexiones lo
    /// avise; un fallo pasajero solo interrumpe la pasada.
    /// </summary>
    [Theory]
    [InlineData("Integraciones.Microsoft365.ErrorApi", true)]
    [InlineData(CodigosErrorMicrosoft365.Transitorio, false)]
    [InlineData(CodigosErrorMicrosoft365.TiempoAgotado, false)]
    [InlineData(CodigosErrorMicrosoft365.ErrorRed, false)]
    public async Task Un_fallo_del_recorrido_por_id_que_no_es_pasajero_atasca_y_uno_pasajero_interrumpe(string codigo, bool atasca)
    {
        const string correo = "persona@ejemplo.test";
        var escenario = new Escenario(TimeSpan.FromHours(3));
        var segundo = ConexionIntegracion.SegundoDe(escenario.Marca.AddMinutes(10));
        var delSegundo = DelSegundo(segundo, 2);
        escenario.Pagina(hayMas: true, delSegundo);
        escenario.Pagina(hayMas: true, delSegundo);
        escenario.Graph.PaginasEnSegundo.Add(Result.Fallo<PaginaMensajesRecibidosGraphDto>(
            Error.Crear(codigo, $"No se pudo recorrer el correo de {correo}.")));
        var registro = new RegistroQueCapturaTodo<RecuperacionHuecoCorreoService>();

        var resultado = await escenario.Servicio(registro).RecuperarConexionAsync(escenario.Conexion.Id, CancellationToken.None);

        resultado.Should().Be(atasca ? ResultadoRecuperacionHueco.Atascada : ResultadoRecuperacionHueco.Interrumpida);
        escenario.Conexion.RecuperacionHuecoAtascadaEnUtc.Should().Be(atasca ? segundo : null);
        escenario.Conexion.RecuperacionHuecoCursorUtc.Should().Be(segundo);
        escenario.Conexion.HuecoPendienteDesdeUtc.Should().Be(escenario.Marca);
        registro.DebeEstarLimpioDeDatosPersonales(correo);
        registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning).Which.Contenido
            .Should().Contain(atasca ? "el recorrido por Id de ese segundo falló" : "Falló la página")
            .And.Contain($"ConexionId={escenario.Conexion.Id}")
            .And.Contain($"CodigoError={codigo}");
    }

    [Fact]
    public async Task Lo_nuevo_de_una_pagina_se_encola_en_eventos_de_a_lo_sumo_cincuenta_ids_en_el_mismo_guardado()
    {
        var escenario = new Escenario(TimeSpan.FromHours(3));
        escenario.Pagina(hayMas: false, [.. Enumerable.Range(0, 120).Select(i => escenario.Mensaje($"m{i}", i))]);

        await escenario.PasadaAsync();

        escenario.Eventos.Eventos.Select(e => e.PayloadCrudo.Split(',').Length).Should().Equal(
            RecuperacionHuecoCorreoService.MaximoMensajesPorEvento, RecuperacionHuecoCorreoService.MaximoMensajesPorEvento, 20);
        escenario.Eventos.Eventos.Select(e => e.CubreDesdeUtc).Should().Equal(
            escenario.Marca, escenario.Marca.AddMinutes(50), escenario.Marca.AddMinutes(100));
    }

    [Fact]
    public async Task Un_fallo_en_la_segunda_pagina_no_limpia_la_marca_y_la_pasada_siguiente_reanuda_desde_el_cursor()
    {
        var escenario = new Escenario(TimeSpan.FromHours(3));
        escenario.Pagina(hayMas: true, escenario.Mensaje("m1", 10), escenario.Mensaje("m2", 20));
        escenario.Graph.PaginasRecibidos.Add(Result.Fallo<PaginaMensajesRecibidosGraphDto>(
            Error.Crear("Integraciones.Microsoft365.ListadoIlegible", "200 sin value")));

        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.Interrumpida);

        escenario.Conexion.HuecoPendienteDesdeUtc.Should().Be(escenario.Marca);
        escenario.Conexion.RecuperacionHuecoListadoCompleto.Should().BeFalse();
        escenario.Conexion.RecuperacionHuecoCursorUtc.Should().Be(escenario.Marca.AddMinutes(20), "la página 1 quedó guardada");
        escenario.Eventos.Eventos.Should().ContainSingle();

        escenario.Pagina(hayMas: false, escenario.Mensaje("m2", 20), escenario.Mensaje("m3", 25));
        escenario.IngerirTodo();

        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.PendienteIngesta);

        escenario.Graph.ListadosRecibidosPedidos[2].DesdeUtc.Should().Be(escenario.Marca.AddMinutes(20), "reanuda desde el cursor");
        escenario.Eventos.Eventos.Last().PayloadCrudo.Should().Be(
            "recuperacion:m2,m3",
            "el evento de m2 ya terminó y este falso no deja m2 en ninguna conversación: no consta ingerido ni en curso, así que se vuelve a encolar");
        escenario.Conexion.RecuperacionHuecoCubreDesdeUtc.Should().Be(escenario.Marca, "sigue siendo la misma recuperación");
        escenario.Conexion.RecuperacionHuecoListadoCompleto.Should().BeTrue();
    }

    [Fact]
    public async Task Una_pasada_sobre_una_recuperacion_anulada_y_reiniciada_con_los_mismos_valores_no_guarda_su_pagina()
    {
        var escenario = new Escenario(TimeSpan.FromHours(3));
        escenario.Pagina(hayMas: false, escenario.Mensaje("m1", 10));
        // Mientras esta pasada espera a Graph, otra réplica ve una pérdida (que no mueve la marca) y la anula, y otra
        // pasada empieza una recuperación nueva: misma cobertura, mismo cursor, sin listado completo.
        escenario.Graph.AlListarRecibidos = indice =>
        {
            if (indice != 0)
                return;
            escenario.Conexion.RegistrarNotificacionDescartada(DateTime.UtcNow.AddHours(2)).Should().BeTrue();
            escenario.Conexion.IniciarRecuperacionHueco(DateTime.UtcNow).Should().Be(escenario.Marca, "control: mismos valores");
        };

        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.Anulada);

        escenario.Eventos.Eventos.Should().BeEmpty("la página leída para la recuperación anulada no se encola en la nueva");
        escenario.Conexion.RecuperacionHuecoCursorUtc.Should().Be(escenario.Marca);
        escenario.Conexion.RecuperacionHuecoListadoCompleto.Should().BeFalse();
    }

    [Fact]
    public async Task Una_pasada_sobre_una_recuperacion_anulada_y_reiniciada_no_registra_su_atasco_en_la_nueva()
    {
        var escenario = new Escenario(TimeSpan.FromHours(3));
        // Página atascada: vacía con más detrás.
        escenario.Pagina(hayMas: true);
        escenario.Graph.AlListarRecibidos = indice =>
        {
            if (indice != 0)
                return;
            escenario.Conexion.RegistrarNotificacionDescartada(DateTime.UtcNow.AddHours(2)).Should().BeTrue();
            escenario.Conexion.IniciarRecuperacionHueco(DateTime.UtcNow).Should().Be(escenario.Marca, "control: mismos valores");
        };

        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.Anulada);

        escenario.Conexion.RecuperacionHuecoAtascadaEnUtc.Should().BeNull("el atasco de la recuperación anulada no se apunta en la nueva");
    }

    [Fact]
    public async Task El_canje_del_token_no_recibe_la_cancelacion_del_llamador()
    {
        var escenario = new Escenario(TimeSpan.FromHours(3));
        escenario.Pagina(hayMas: false);
        using var cancelacion = new CancellationTokenSource();

        await escenario.PasadaAsync(cancelacion.Token);

        escenario.Graph.CancelacionesDeToken.Should().NotBeEmpty()
            .And.OnlyContain(c => !c.CanBeCanceled, "un canje que ya rotó la credencial tiene que llegar a guardarse");
    }

    [Fact]
    public async Task Una_perdida_registrada_a_mitad_anula_la_recuperacion_y_no_guarda_la_pagina()
    {
        var escenario = new Escenario(TimeSpan.FromHours(3));
        escenario.Pagina(hayMas: true, escenario.Mensaje("m1", 10));
        escenario.Pagina(hayMas: false, escenario.Mensaje("m2", 20));
        // Mientras se lee la página 2, la ingesta descarta una notificación reciente: la marca no se mueve, pero la
        // recuperación se anula en la fila.
        escenario.Graph.AlListarRecibidos = indice =>
        {
            if (indice == 1)
                escenario.Conexion.RegistrarNotificacionDescartada(DateTime.UtcNow.AddHours(2)).Should().BeTrue();
        };

        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.Anulada);

        escenario.Eventos.Eventos.Should().ContainSingle("la página 2 no se encola sobre una recuperación anulada");
        escenario.Conexion.HuecoPendienteDesdeUtc.Should().Be(escenario.Marca);
        escenario.Conexion.RecuperacionHuecoEnCurso.Should().BeFalse();
    }

    [Fact]
    public async Task Si_la_conexion_deja_de_estar_operativa_entre_paginas_no_vuelve_a_llamar_a_Graph()
    {
        var escenario = new Escenario(TimeSpan.FromHours(3));
        escenario.Pagina(hayMas: true, escenario.Mensaje("m1", 10));
        escenario.Pagina(hayMas: false, escenario.Mensaje("m2", 20));
        escenario.Conexiones.AlReleer = vez =>
        {
            if (vez == 2)
                escenario.Conexiones.NoOperativasEnBase.Add(escenario.Conexion.Id);
        };

        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.Interrumpida);

        escenario.Graph.ListadosRecibidosPedidos.Should().ContainSingle();
        escenario.Conexiones.VecesReleido.Should().Be(2, "la puerta se relee antes de cada llamada a Graph");
        escenario.Conexion.HuecoPendienteDesdeUtc.Should().Be(escenario.Marca);
    }

    [Fact]
    public async Task Sin_suscripcion_viva_no_limpia_la_marca()
    {
        var escenario = new Escenario(TimeSpan.FromHours(3));
        escenario.Suscripciones.SustituirEnBase(escenario.Conexion.Id, "sub-2", DateTime.UtcNow.AddMinutes(-1));
        escenario.Pagina(hayMas: false, escenario.Mensaje("m1", 10));

        await escenario.PasadaAsync();
        escenario.IngerirTodo();

        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.SinRecuperar);
        escenario.Conexion.HuecoPendienteDesdeUtc.Should().Be(escenario.Marca);
    }

    [Fact]
    public async Task Un_evento_de_recuperacion_retenido_impide_limpiar()
    {
        var escenario = new Escenario(TimeSpan.FromHours(3));
        escenario.Pagina(hayMas: false, escenario.Mensaje("m1", 10));

        await escenario.PasadaAsync();
        var evento = escenario.Eventos.Eventos.Single();
        evento.MarcarEnProceso();
        evento.EsperarVerificacion("identidad sin verificar", DateTime.UtcNow);

        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.PendienteIngesta);
        escenario.Conexion.HuecoPendienteDesdeUtc.Should().Be(escenario.Marca);
    }

    [Fact]
    public async Task Una_marca_mas_antigua_que_el_tope_lee_solo_los_ultimos_siete_dias_y_se_queda()
    {
        var escenario = new Escenario(TimeSpan.FromDays(10));
        escenario.Pagina(hayMas: false);

        await escenario.PasadaAsync();

        var desde = escenario.Graph.ListadosRecibidosPedidos.Single().DesdeUtc;
        desde.Should().BeCloseTo(DateTime.UtcNow - ConexionIntegracion.AntiguedadMaximaRecuperacion, TimeSpan.FromMinutes(1));
        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.Truncada);
        escenario.Conexion.HuecoPendienteDesdeUtc.Should().Be(escenario.Marca);
        escenario.Graph.ListadosRecibidosPedidos.Should().ContainSingle("terminada y truncada, no se vuelve a listar");
    }

    /// <summary>
    /// Issue #2263: el indicador del recorrido por Id puesto en otra pasada (aquí por reflexión, para aislarlo del recorrido
    /// real) se respeta al terminar el listado: la marca se queda.
    /// </summary>
    [Fact]
    public async Task Una_recuperacion_recorrida_por_id_en_la_otra_ranura_termina_sin_limpiar_la_marca()
    {
        var escenario = new Escenario(TimeSpan.FromHours(3));
        escenario.Pagina(hayMas: false, escenario.Mensaje("m1", 10));
        await escenario.PasadaAsync();
        escenario.IngerirTodo();
        typeof(ConexionIntegracion).GetProperty(nameof(ConexionIntegracion.RecuperacionHuecoRecorridaPorId))!
            .SetValue(escenario.Conexion, true);

        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.RecorridaPorIdSinVerificar);

        escenario.Conexion.HuecoPendienteDesdeUtc.Should().Be(escenario.Marca, "el recorrido por Id está sin verificar contra Graph real");
        escenario.Conexion.RecuperacionHuecoRecorridaPorId.Should().BeTrue();
        escenario.Graph.ListadosRecibidosPedidos.Should().ContainSingle("con el listado completo no se vuelve a listar");
    }

    [Fact]
    public async Task El_tope_de_mensajes_por_pasada_corta_y_la_siguiente_sigue_desde_el_cursor()
    {
        const int porPagina = 1000;
        var escenario = new Escenario(TimeSpan.FromHours(120));
        for (var pagina = 0; pagina < 6; pagina++)
            escenario.Pagina(hayMas: true,
                [.. Enumerable.Range(0, porPagina).Select(i => escenario.Mensaje($"p{pagina}-{i}", pagina * porPagina + i))]);

        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.Parcial);

        var paginas = RecuperacionHuecoCorreoService.MaximoMensajesPorPasada / porPagina;
        escenario.Graph.ListadosRecibidosPedidos.Should().HaveCount(paginas);
        var cursor = escenario.Marca.AddMinutes(paginas * porPagina - 1);
        escenario.Conexion.RecuperacionHuecoCursorUtc.Should().Be(cursor);
        escenario.Conexion.HuecoPendienteDesdeUtc.Should().Be(escenario.Marca);

        // Pasada siguiente: desde el cursor (ge), sin repetir lo ya leído salvo el último segundo.
        escenario.Graph.PaginasRecibidos.RemoveRange(paginas, escenario.Graph.PaginasRecibidos.Count - paginas);
        escenario.Pagina(hayMas: false, escenario.Mensaje($"p{paginas - 1}-{porPagina - 1}", paginas * porPagina - 1),
            escenario.Mensaje("nuevo", paginas * porPagina + 10));
        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.PendienteIngesta);
        escenario.Graph.ListadosRecibidosPedidos[paginas].DesdeUtc.Should().Be(cursor);
        escenario.Eventos.Eventos.Last().PayloadCrudo.Should().Be(
            "recuperacion:nuevo", "lo releído de otra pasada ya está en un evento de recuperación pendiente");
        escenario.Conexion.RecuperacionHuecoListadoCompleto.Should().BeTrue();
    }

    [Fact]
    public async Task El_tope_de_paginas_por_pasada_corta_y_la_siguiente_sigue_desde_el_cursor()
    {
        var escenario = new Escenario(TimeSpan.FromHours(3));
        for (var pagina = 0; pagina < RecuperacionHuecoCorreoService.MaximoPaginasPorPasada + 5; pagina++)
            escenario.Pagina(hayMas: true, escenario.Mensaje($"m{pagina}", pagina + 1));

        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.Parcial);

        escenario.Graph.ListadosRecibidosPedidos.Should().HaveCount(RecuperacionHuecoCorreoService.MaximoPaginasPorPasada);
        var cursor = escenario.Marca.AddMinutes(RecuperacionHuecoCorreoService.MaximoPaginasPorPasada);
        escenario.Conexion.RecuperacionHuecoCursorUtc.Should().Be(cursor);

        // Pasada siguiente: las cinco páginas que quedan y, tras ellas, una vacía sin más detrás.
        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.PendienteIngesta);
        escenario.Graph.ListadosRecibidosPedidos[RecuperacionHuecoCorreoService.MaximoPaginasPorPasada].DesdeUtc.Should().Be(cursor);
        escenario.Conexion.RecuperacionHuecoListadoCompleto.Should().BeTrue();
    }

    /// <summary>
    /// Issue #2263: si la página por fecha que descubre un segundo lleno es la última que permite el tope, la pasada corta
    /// ahí en vez de pedir la primera página del recorrido por Id, y la siguiente entra en el recorrido desde el cursor.
    /// </summary>
    [Fact]
    public async Task El_tope_de_paginas_corta_antes_de_empezar_el_recorrido_por_id()
    {
        var escenario = new Escenario(TimeSpan.FromHours(3));
        var segundo = ConexionIntegracion.SegundoDe(escenario.Marca.AddMinutes(19));
        var delSegundo = DelSegundo(segundo, 5);
        // Un mensaje por minuto: cada página por fecha (de 3, ge el segundo del cursor) avanza dos minutos, así que la
        // novena deja el cursor en el segundo lleno y la décima, la última del tope, solo trae mensajes de ese segundo.
        escenario.Graph.BuzonSimulado =
            [.. Enumerable.Range(1, 18).Select(i => escenario.Mensaje($"m{i:D2}", i)), .. delSegundo];
        escenario.Graph.TamanoPaginaSimulada = 3;

        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.Parcial);

        escenario.Graph.ListadosRecibidosPedidos.Should().HaveCount(RecuperacionHuecoCorreoService.MaximoPaginasPorPasada);
        escenario.Graph.ListadosEnSegundoPedidos.Should().BeEmpty("el tope se comprueba antes de pedir la página siguiente");
        escenario.Conexion.RecuperacionHuecoCursorUtc.Should().Be(segundo);

        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.PendienteIngesta);
        escenario.Graph.ListadosEnSegundoPedidos.Should().NotBeEmpty();
        IdsEncolados(escenario).Should().BeEquivalentTo(
            [.. Enumerable.Range(1, 18).Select(i => $"m{i:D2}"), .. delSegundo.Select(m => m.MensajeExternoId)],
            o => o.WithoutStrictOrdering(), "cada mensaje del buzón se encola, y una sola vez");
        IdsEncolados(escenario).Should().OnlyHaveUniqueItems();
        escenario.Conexion.RecuperacionHuecoListadoCompleto.Should().BeTrue();
    }

    [Fact]
    public async Task Con_el_cerrojo_ocupado_no_llama_a_Graph()
    {
        var escenario = new Escenario(TimeSpan.FromHours(3));
        escenario.Cerrojo.Ocupadas.Add(escenario.Conexion.Id);

        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.Ocupada);

        escenario.Graph.ListadosRecibidosPedidos.Should().BeEmpty();
        escenario.UnitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Una_conexion_no_operativa_no_se_recupera()
    {
        var escenario = new Escenario(TimeSpan.FromHours(3));
        escenario.Conexion.Deshabilitar();

        (await escenario.PasadaAsync()).Should().Be(ResultadoRecuperacionHueco.SinRecuperar);

        escenario.Graph.ListadosRecibidosPedidos.Should().BeEmpty();
    }

    [Fact]
    public async Task La_cancelacion_no_se_traga()
    {
        var escenario = new Escenario(TimeSpan.FromHours(3));
        using var cancelacion = new CancellationTokenSource();
        escenario.Pagina(hayMas: true, escenario.Mensaje("m1", 10));
        escenario.Graph.AlListarRecibidos = _ => cancelacion.Cancel();

        var pasada = () => escenario.Servicio().RecuperarDelTenantActualAsync(cancelacion.Token);

        await pasada.Should().ThrowAsync<OperationCanceledException>();
        escenario.Conexion.HuecoPendienteDesdeUtc.Should().Be(escenario.Marca);
        escenario.Descarte.Veces.Should().Be(0);
    }

    [Fact]
    public async Task Un_fallo_al_guardar_descarta_lo_rastreado_y_no_detiene_a_las_demas_conexiones()
    {
        var escenario = new Escenario(TimeSpan.FromHours(3));
        escenario.UnitOfWork.ExcepcionAlGuardar = new InvalidOperationException("colisión de concurrencia");

        await escenario.Servicio().RecuperarDelTenantActualAsync(CancellationToken.None);

        escenario.Descarte.Veces.Should().Be(1);
        escenario.Graph.ListadosRecibidosPedidos.Should().BeEmpty("el inicio no llegó a guardarse");
    }

    [Fact]
    public async Task El_registro_del_fallo_al_recuperar_un_hueco_excluye_el_correo_y_la_excepcion()
    {
        const string correo = "persona@ejemplo.test";
        var escenario = new Escenario(TimeSpan.FromHours(3));
        escenario.UnitOfWork.ExcepcionAlGuardar = new InvalidOperationException($"No se pudo guardar el hueco de {correo}.");
        var registro = new RegistroQueCapturaTodo<RecuperacionHuecoCorreoService>();

        await escenario.Servicio(registro).RecuperarDelTenantActualAsync(CancellationToken.None);

        registro.DebeEstarLimpioDeDatosPersonales(correo);
        registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning).Which.Contenido
            .Should().Contain("Falló la recuperación del hueco de correo")
            .And.Contain($"ConexionId={escenario.Conexion.Id}")
            .And.Contain("Diagnostico=InvalidOperationException");
    }

    [Fact]
    public async Task El_registro_de_una_pagina_fallida_usa_el_codigo_del_error()
    {
        const string correo = "persona@ejemplo.test";
        var escenario = new Escenario(TimeSpan.FromHours(3));
        escenario.Graph.PaginasRecibidos.Add(Result.Fallo<PaginaMensajesRecibidosGraphDto>(
            Error.Crear(CodigosErrorMicrosoft365.Transitorio, $"No se pudo listar el correo de {correo}.")));
        var registro = new RegistroQueCapturaTodo<RecuperacionHuecoCorreoService>();

        await escenario.Servicio(registro).RecuperarDelTenantActualAsync(CancellationToken.None);

        registro.DebeEstarLimpioDeDatosPersonales(correo);
        registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning).Which.Contenido
            .Should().Contain("Falló la página")
            .And.Contain($"ConexionId={escenario.Conexion.Id}")
            .And.Contain($"CodigoError={CodigosErrorMicrosoft365.Transitorio}");
    }

    [Fact]
    public async Task El_fallo_del_token_para_recuperar_un_hueco_registra_el_codigo_del_error()
    {
        var escenario = new Escenario(TimeSpan.FromHours(3));
        escenario.Graph.FallaTokenAplicacion = true;
        var registro = new RegistroQueCapturaTodo<RecuperacionHuecoCorreoService>();

        var resultado = await escenario.Servicio(registro).RecuperarConexionAsync(escenario.Conexion.Id, CancellationToken.None);

        resultado.Should().Be(ResultadoRecuperacionHueco.Interrumpida);
        escenario.Graph.DirectoriosConTokenDeAplicacion.Should().ContainSingle();
        escenario.Graph.ListadosRecibidosPedidos.Should().BeEmpty();
        registro.DebeEstarLimpioDeDatosPersonales(escenario.Conexion.BuzonEmail, "fallo simulado");
        registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning).Which.Contenido
            .Should().Contain("Sin token para recuperar el hueco")
            .And.Contain($"ConexionId={escenario.Conexion.Id}")
            .And.Contain("CodigoError=Integraciones.Microsoft365.PermisoSinAcotar");
    }

    [Fact]
    public async Task El_fallo_de_la_comprobacion_por_fecha_al_retomar_por_id_registra_el_codigo_del_error()
    {
        const string correo = "persona@ejemplo.test";
        var escenario = new Escenario(TimeSpan.FromHours(3));
        escenario.Conexion.IniciarRecuperacionHueco(DateTime.UtcNow);
        escenario.Conexion.AvanzarRecuperacionHuecoEnSegundo("s00", hayMas: true);
        var segundo = ConexionIntegracion.SegundoDe(escenario.Marca);
        escenario.Graph.PaginasEnSegundo.Add(Result.Exito(new PaginaMensajesRecibidosGraphDto([new("s01", segundo)], HayMas: false)));
        escenario.Graph.PaginasRecibidos.Add(Result.Fallo<PaginaMensajesRecibidosGraphDto>(
            Error.Crear(CodigosErrorMicrosoft365.Transitorio, $"No se pudo comprobar el correo de {correo}.")));
        var registro = new RegistroQueCapturaTodo<RecuperacionHuecoCorreoService>();

        var resultado = await escenario.Servicio(registro).RecuperarConexionAsync(escenario.Conexion.Id, CancellationToken.None);

        resultado.Should().Be(ResultadoRecuperacionHueco.Interrumpida);
        escenario.Graph.ListadosEnSegundoPedidos.Should().ContainSingle().Which.DespuesDeId.Should().Be("s00");
        escenario.Graph.ListadosRecibidosPedidos.Should().ContainSingle().Which.DesdeUtc.Should().Be(segundo);
        escenario.Conexion.RecuperacionHuecoCursorId.Should().Be("s00");
        registro.DebeEstarLimpioDeDatosPersonales(correo);
        registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning).Which.Contenido
            .Should().Contain("Falló la página")
            .And.Contain("Pagina=2")
            .And.Contain($"ConexionId={escenario.Conexion.Id}")
            .And.Contain($"CodigoError={CodigosErrorMicrosoft365.Transitorio}");
    }
}
