using CaeManager.Application.Centros.Queries.ObtenerCanalesGestionDeCentro;
using CaeManager.Application.Comercial.LineaOutbound;
using CaeManager.Application.Visitas.Queries.ObtenerComoSeEntraEnCentro;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Comunicaciones;
using CaeManager.Application.Tests.Configuracion;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Visitas;
using CaeManager.Application.Visitas.Queries.ObtenerVisitasAnterioresDeCentro;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Plataforma;
using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Visitas;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Application.Tests.Visitas;

/// <summary>
/// «Cómo se entra aquí» (GD-2b). Las dos lecturas de Centro 360 que compone se ejecutan de verdad, así que el alcance se
/// prueba con las mismas reglas que las pantallas de origen.
/// </summary>
public class ObtenerComoSeEntraEnCentroQueryTests
{
    private static readonly DateTime Peticion = new(2026, 11, 10, 9, 0, 0, DateTimeKind.Utc);

    private readonly CentrosQueryContextFalso _centros = new();
    private readonly ProveedoresPlataformaCaeQueryContextFalso _proveedores = new();
    private readonly ComunicacionesQueryContextFalso _comunicaciones = new();
    private readonly IntegracionesQueryContextFalso _integraciones = new();
    private readonly TrabajadoresQueryContextFalso _trabajadores = new();
    private readonly VisitasFalsas _visitas = new();
    private readonly Guid _enCartera = Guid.NewGuid();

    /// <summary>Por cada descarte de memorias, revalidación y lectura delegada: si ocurrió dentro de la instantánea.</summary>
    private readonly List<(string Paso, bool Dentro)> _pasos = [];
    private readonly SesionDePrueba _sesion;

    public ObtenerComoSeEntraEnCentroQueryTests() =>
        _sesion = new SesionDePrueba(() => _pasos.Add(("revalidacion", _comunicaciones.DentroDeInstantanea)));

    private Centro UnCentro()
    {
        var centro = new Centro(Guid.NewGuid(), Guid.NewGuid(), "Planta norte");
        _centros.ListaCentros.Add(centro);
        _centros.ListaCanalesGestionDocumental.Add(
            CanalGestionDocumental.PorEmail(centro.Id, "Acceso", "cae@ejemplo.test", "Marta"));
        return centro;
    }

    /// <summary>
    /// Con hilo de origen deja el rastro de <c>CrearVisitaCommand</c>: el evento que la nombra y la sugerencia que confirmó, sobre
    /// <paramref name="pedidaEn"/> o, por defecto, el primer mensaje del hilo.
    /// </summary>
    private Visita UnaVisita(Centro centro, int diasAtras, Conversacion? origen = null,
        OrigenVisita origenVisita = OrigenVisita.Plataforma, DateTime? peticion = null, Mensaje? pedidaEn = null, bool conRastro = true)
    {
        var dia = DiaDeNegocio.Hoy().AddDays(-diasAtras);
        var visita = new Visita(centro.Id, dia, dia, null, origenVisita);
        if (origen is not null)
        {
            visita.RegistrarOrigenSolicitud(origen.Id, peticion ?? Peticion);
            Registrar(origen);
            if (conRastro)
            {
                Evento(origen, visita.Id);
                if ((pedidaEn ?? _comunicaciones.ListaMensajes.FirstOrDefault(m => m.ConversacionId == origen.Id)) is { } mensaje)
                    Sugerencia(mensaje, ResolucionSugerencia.Confirmada);
            }
        }

        _visitas.Lista.Add(visita);
        return visita;
    }

    private Conversacion Registrar(Conversacion conversacion)
    {
        if (!_comunicaciones.ListaConversaciones.Contains(conversacion))
            _comunicaciones.ListaConversaciones.Add(conversacion);
        return conversacion;
    }

    private Mensaje Mensaje(Conversacion conversacion, DireccionMensaje direccion, DateTime fechaUtc, string fichero,
        bool automatico = false, bool incrustado = false, string remitente = "alguien@ejemplo.test")
    {
        var mensaje = conversacion.AgregarMensaje(direccion, CanalConversacion.Correo, remitente, "<p>Hola</p>",
            fechaUtc, esAutomatico: automatico);
        _comunicaciones.ListaMensajes.Add(mensaje);
        _comunicaciones.ListaAdjuntosMensaje.Add(
            new AdjuntoMensaje(mensaje.Id, fichero, "application/pdf", 10, $"adjuntos/{fichero}", incrustado));
        return mensaje;
    }

    private Task<ComoSeEntraEnCentroDto?> LeerAsync(
        Guid centroId, IReadOnlyList<Guid>? centrosVisibles = null, IReadOnlyList<Guid>? trabajadoresVisibles = null,
        string rol = "GestorCae", bool comunicacionesAbiertas = true, IAlcanceDatosService? conAlcance = null,
        IMemoPorContexto? otraMemo = null)
    {
        var alcance = conAlcance ?? new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_enCartera],
            trabajadorIdsVisibles: trabajadoresVisibles, centroIdsVisibles: centrosVisibles ?? [centroId]);
        var mediador = new MediadorDeLasLecturas(
            new ObtenerCanalesGestionDeCentroQueryHandler(_centros, _proveedores, alcance, new CaeManager.Application.Documentos.Acreditacion.AcreditacionesDelCanalService(new CaeManager.Application.Tests.Documentos.DocumentosQueryContextFalso(), new CaeManager.Application.Tests.Documentos.AcreditacionDocumentoPlataformaRepositorioFalso())),
            new ObtenerVisitasAnterioresDeCentroQueryHandler(_visitas, _trabajadores, alcance,
                _comunicaciones, _integraciones, new CurrentUserServiceFalso(Guid.NewGuid(), rol),
                new TenantActualFijo(Guid.NewGuid()), new Modulo(comunicacionesAbiertas), PoliticaNotaInternaPruebas.Con(rol)),
            () => _pasos.Add(("lectura", _comunicaciones.DentroDeInstantanea)));
        var memo = new Memoria(() => _pasos.Add(("descarte de la memo", _comunicaciones.DentroDeInstantanea)));
        var pieza = new LecturaConVisibilidad(
            _comunicaciones, new Memoria(() => _pasos.Add(("descarte del alcance", _comunicaciones.DentroDeInstantanea))),
            otraMemo is null ? [memo] : [memo, otraMemo], _sesion, _sesion, MemoriasDePrueba.Crear());

        return new ObtenerComoSeEntraEnCentroQueryHandler(mediador, _centros, _visitas, _comunicaciones, alcance, pieza)
            .Handle(new(centroId), CancellationToken.None);
    }

    [Fact]
    public async Task Un_Centro_fuera_de_la_cartera_no_da_nada()
    {
        var centro = UnCentro();
        UnaVisita(centro, 3, new Conversacion("Acceso", _enCartera));

        (await LeerAsync(centro.Id, centrosVisibles: [Guid.NewGuid()])).Should().BeNull();
    }

    [Fact]
    public async Task Un_Centro_que_no_existe_en_el_ambito_no_da_nada_aunque_el_alcance_lo_admita()
    {
        (await LeerAsync(Guid.NewGuid())).Should().BeNull();
    }

    [Fact]
    public async Task La_visibilidad_y_los_adjuntos_se_leen_en_una_sola_instantanea_con_el_alcance_recalculado_dentro()
    {
        var centro = UnCentro();
        var hilo = new Conversacion("Acceso", _enCartera);
        Mensaje(hilo, DireccionMensaje.Entrante, Peticion, "formulario-del-centro.pdf");
        Mensaje(hilo, DireccionMensaje.Saliente, Peticion.AddHours(1), "tc2.pdf");
        UnaVisita(centro, 3, hilo);

        await LeerAsync(centro.Id);

        _comunicaciones.InstantaneasAbiertas.Should().Be(1);
        _comunicaciones.ConsultasFueraDeInstantanea.Should().Be(0);
        _pasos.Should().OnlyContain(p => p.Dentro);
        _pasos.Select(p => p.Paso).Should().Equal(
            ["descarte del alcance", "descarte de la memo", "lectura", "lectura", "lectura", "descarte del alcance", "descarte de la memo"],
            "ni lo memoizado antes de la foto vale dentro, ni lo memoizado dentro vale después");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Con_una_Sesion_Privilegiada_seleccionada_solo_se_lee_si_sigue_resolviendo(bool vigente)
    {
        var centro = UnCentro();
        UnaVisita(centro, 3, new Conversacion("Acceso", _enCartera));
        _sesion.HaySeleccionada = true;
        _sesion.Vigente = _ => vigente;

        var resultado = await LeerAsync(centro.Id);

        (resultado is not null).Should().Be(vigente);
        _pasos.Where(p => p.Paso == "revalidacion").Should().Equal(("revalidacion", true));
        _pasos.Any(p => p.Paso == "lectura").Should().Be(vigente);
        (_visitas.LecturasDeVisitas > 0).Should().Be(vigente, "sin sesión que resuelva no se lee nada");
    }

    [Fact]
    public async Task El_acceso_perdido_entre_un_intento_y_su_repeticion_no_devuelve_lo_leido_en_el_primero()
    {
        var centro = UnCentro();
        UnaVisita(centro, 3, new Conversacion("Acceso", _enCartera));
        _comunicaciones.IntentosDeLaInstantaneaEstricta = 2;
        _sesion.HaySeleccionada = true;
        _sesion.Vigente = revalidacion => revalidacion == 1;

        (await LeerAsync(centro.Id)).Should().BeNull();

        _pasos.Should().Contain(("lectura", true), "control: el primer intento sí leyó");
        _pasos.Count(p => p.Paso == "revalidacion").Should().Be(2);
    }

    /// <summary>
    /// Con el marco que <see cref="AmbitoInboundBehavior{TRequest,TResponse}"/> fija a esta petición y el
    /// <see cref="CriterioDeOutbound"/> real, cuya memo dura 60 segundos: el cierre se nota en la consulta siguiente.
    /// </summary>
    [Fact]
    public async Task Cuando_el_Tenant_pasa_a_solo_Inbound_la_consulta_siguiente_ya_no_da_nada()
    {
        var centro = UnCentro();
        UnaVisita(centro, 3, new Conversacion("Acceso", _enCartera));
        var soloInbound = new SoloInboundVariable();
        await using var servicios = new ServiceCollection()
            .AddSingleton<ITenantActual>(new TenantActualFijo(Guid.NewGuid()))
            .AddSingleton<ITenantSoloInbound>(soloInbound)
            .BuildServiceProvider();
        var criterio = new CriterioDeOutbound(servicios);
        var alcance = new AlcanceConCriterioDeOutbound(criterio, _enCartera, centro.Id);
        Task<ComoSeEntraEnCentroDto?> PreguntarAsync() =>
            new AmbitoInboundBehavior<ObtenerComoSeEntraEnCentroQuery, ComoSeEntraEnCentroDto?>().Handle(
                new(centro.Id), _ => LeerAsync(centro.Id, conAlcance: alcance, otraMemo: criterio), CancellationToken.None);
        (await PreguntarAsync()).Should().NotBeNull("control: con Outbound abierto sí contesta");
        (await criterio.CierraPorSoloInboundAsync(PapelActivo.TenantDeOrigen)).Should().BeFalse();

        soloInbound.Valor = true;

        (await criterio.CierraPorSoloInboundAsync(PapelActivo.TenantDeOrigen)).Should().BeFalse("control: la memo sigue abierta");
        (await PreguntarAsync()).Should().BeNull();
    }

    [Fact]
    public async Task Del_hilo_que_quien_consulta_no_puede_abrir_no_sale_ni_el_enlace_ni_lo_enviado()
    {
        var centro = UnCentro();
        var hilo = new Conversacion("Acceso de otra cartera", Guid.NewGuid());
        Mensaje(hilo, DireccionMensaje.Saliente, Peticion.AddHours(1), "tc2.pdf");
        var visita = UnaVisita(centro, 3, hilo);

        var resultado = await LeerAsync(centro.Id);

        resultado!.UltimaVisita!.VisitaId.Should().Be(visita.Id, "la Visita se ve en Centro 360 aunque el hilo no");
        resultado.UltimaVisita.Conversacion.Should().BeNull();
        resultado.UltimosHilos.Should().BeEmpty();
    }

    /// <summary>El paquete automático usó antes otro buzón del mismo dominio reservado, y esos mensajes siguen guardados.</summary>
    [Theory]
    [InlineData(RemitentesSinEnvioReal.PaqueteAutomatico)]
    [InlineData("anterior-automatico@sistema.local")]
    public async Task De_la_ultima_Visita_salen_el_primer_entrante_y_solo_lo_que_salio_de_TALVEG_en_su_hilo(string buzonDelPaquete)
    {
        var centro = UnCentro();
        var otroHilo = new Conversacion("De otra cartera", Guid.NewGuid());
        Mensaje(otroHilo, DireccionMensaje.Saliente, Peticion.AddHours(1), "de-otra-cartera.pdf");
        // Va primera en la lista: una lectura sin filtrar por la Visita tomaría sus datos.
        UnaVisita(centro, 10, otroHilo, peticion: Peticion.AddDays(-60));
        var hilo = new Conversacion("Acceso", _enCartera);
        Mensaje(hilo, DireccionMensaje.Saliente, Peticion.AddDays(-30), "de-antes.pdf");
        Mensaje(hilo, DireccionMensaje.Entrante, Peticion, "formulario-del-centro.pdf");
        Mensaje(hilo, DireccionMensaje.Saliente, Peticion.AddHours(1), "tc2.pdf");
        Mensaje(hilo, DireccionMensaje.Saliente, Peticion.AddHours(1), "firma.png", incrustado: true);
        Mensaje(hilo, DireccionMensaje.Saliente, Peticion.AddHours(2), "acuse.pdf", automatico: true);
        Mensaje(hilo, DireccionMensaje.Saliente, Peticion.AddHours(3), "rebotado.pdf")
            .ActualizarEstadoEntrega(EstadoEntregaMensaje.Fallido);
        Mensaje(hilo, DireccionMensaje.Saliente, Peticion.AddHours(4), "paquete.zip", remitente: buzonDelPaquete);
        Mensaje(hilo, DireccionMensaje.Saliente, Peticion.AddHours(5), "simulado.pdf", remitente: RemitentesSinEnvioReal.Simulado);
        var finDeLaVisita = DiaDeNegocio.InicioEnUtc(DiaDeNegocio.Hoy().AddDays(-2));
        Mensaje(hilo, DireccionMensaje.Saliente, finDeLaVisita.AddMinutes(-1), "el-ultimo-dia.pdf");
        Mensaje(hilo, DireccionMensaje.Saliente, finDeLaVisita, "despues-de-la-visita.pdf");
        UnaVisita(centro, 3, hilo);

        var conversacion = (await LeerAsync(centro.Id))!.UltimaVisita!.Conversacion!;

        conversacion.ConversacionId.Should().Be(hilo.Id);
        conversacion.PrimerEntranteDelHiloUtc.Should().Be(Peticion);
        conversacion.CanalDeOrigen.Should().BeNull("la Visita no registra por dónde llegó");
        conversacion.AdjuntosEnviados.Should().Equal(
            new AdjuntoEnviadoDto("tc2.pdf", Peticion.AddHours(1)),
            new AdjuntoEnviadoDto("el-ultimo-dia.pdf", finDeLaVisita.AddMinutes(-1)));
    }

    [Theory]
    [InlineData(OrigenVisita.Correo, CanalConversacion.Correo)]
    [InlineData(OrigenVisita.WhatsApp, CanalConversacion.WhatsApp)]
    public async Task El_canal_de_origen_es_el_que_registra_la_Visita(OrigenVisita origen, CanalConversacion esperado)
    {
        var centro = UnCentro();
        var hilo = new Conversacion("Acceso", _enCartera);
        Mensaje(hilo, DireccionMensaje.Entrante, Peticion, "formulario-del-centro.pdf");
        UnaVisita(centro, 3, hilo, origen);

        var conversacion = (await LeerAsync(centro.Id))!.UltimaVisita!.Conversacion!;

        conversacion.CanalDeOrigen.Should().Be(esperado);
        conversacion.AdjuntosEnviados.Should().BeEmpty("atribuible y sin envíos es distinto de no atribuible");
    }

    [Fact]
    public async Task El_primer_entrante_es_el_que_el_hilo_tiene_hoy_y_no_la_fecha_que_apunto_la_Visita()
    {
        var centro = UnCentro();
        var hilo = new Conversacion("Acceso", _enCartera);
        // Entró en el hilo después de crear la Visita, con fecha anterior a la que esta apuntó.
        Mensaje(hilo, DireccionMensaje.Entrante, Peticion.AddDays(-10), "el-mas-antiguo.pdf");
        Mensaje(hilo, DireccionMensaje.Saliente, Peticion.AddDays(-5), "tc2.pdf");
        Mensaje(hilo, DireccionMensaje.Entrante, Peticion, "formulario-del-centro.pdf");
        UnaVisita(centro, 3, hilo, peticion: Peticion);

        var conversacion = (await LeerAsync(centro.Id))!.UltimaVisita!.Conversacion!;

        conversacion.PrimerEntranteDelHiloUtc.Should().Be(Peticion.AddDays(-10));
        conversacion.AdjuntosEnviados!.Select(a => a.NombreArchivo).Should().Equal(
            ["tc2.pdf"], "los envíos se cuentan desde ese mismo primer entrante");
    }

    [Fact]
    public async Task Sin_ningun_entrante_en_el_hilo_no_consta_aunque_la_Visita_apuntara_una_fecha()
    {
        var centro = UnCentro();
        var hilo = new Conversacion("Acceso", _enCartera);
        Mensaje(hilo, DireccionMensaje.Saliente, Peticion.AddHours(1), "tc2.pdf");
        UnaVisita(centro, 3, hilo, peticion: Peticion);

        var conversacion = (await LeerAsync(centro.Id))!.UltimaVisita!.Conversacion!;

        conversacion.ConversacionId.Should().Be(hilo.Id);
        conversacion.PrimerEntranteDelHiloUtc.Should().BeNull();
        conversacion.AdjuntosEnviados.Should().BeNull();
    }

    /// <summary>
    /// La Visita eliminada no está en <c>Visitas</c> (filtro de borrado lógico). Alguien descartó su sugerencia con el formulario
    /// abierto, se creó igual con ese hilo y su evento no llegó a escribirse: solo queda la sugerencia descartada.
    /// </summary>
    [Fact]
    public async Task Una_Visita_eliminada_que_nacio_de_una_sugerencia_descartada_y_sin_evento_impide_atribuir()
    {
        var centro = UnCentro();
        var hilo = new Conversacion("Acceso", _enCartera);
        var primera = Mensaje(hilo, DireccionMensaje.Entrante, Peticion, "primera-peticion.pdf");
        Mensaje(hilo, DireccionMensaje.Saliente, Peticion.AddHours(1), "para-la-eliminada.pdf");
        Sugerencia(primera, ResolucionSugerencia.Descartada);
        var segunda = Mensaje(hilo, DireccionMensaje.Entrante, Peticion.AddDays(1), "segunda-peticion.pdf");
        Mensaje(hilo, DireccionMensaje.Saliente, Peticion.AddDays(1).AddHours(1), "para-la-que-queda.pdf");
        UnaVisita(centro, 3, hilo, pedidaEn: segunda);

        var conversacion = (await LeerAsync(centro.Id))!.UltimaVisita!.Conversacion!;

        conversacion.ConversacionId.Should().Be(hilo.Id, "el enlace al hilo no depende de la atribución");
        conversacion.AdjuntosEnviados.Should().BeNull();
        conversacion.PrimerEntranteDelHiloUtc.Should().BeNull();
    }

    public enum RastroDelHilo
    {
        Completo, SinSuEvento, ConElEventoDeOtra, SoloElEventoDeOtra, SinSugerencia, SoloUnaDescartada, SoloUnaPendiente,
        ConfirmadaAntesDeExistir, ConfirmadaEnElMismoInstante, ConOtraPendiente, ConOtraDescartada, ConOtraConfirmada,
        ConSuPaqueteYElReenviadoAMano, ConDosPaquetesAutomaticos
    }

    /// <summary>
    /// Solo se atribuye con la prueba entera: su evento y ninguno más, una sola sugerencia, confirmada al crearla, y como mucho un
    /// paquete automático. El que reenvía una persona sale del buzón conectado: no es de otra Visita, y sale como enviado.
    /// </summary>
    [Theory]
    [InlineData(RastroDelHilo.Completo)]
    [InlineData(RastroDelHilo.ConfirmadaEnElMismoInstante)]
    [InlineData(RastroDelHilo.ConSuPaqueteYElReenviadoAMano)]
    [InlineData(RastroDelHilo.ConDosPaquetesAutomaticos)]
    [InlineData(RastroDelHilo.SinSuEvento)]
    [InlineData(RastroDelHilo.ConElEventoDeOtra)]
    [InlineData(RastroDelHilo.SoloElEventoDeOtra)]
    [InlineData(RastroDelHilo.SinSugerencia)]
    [InlineData(RastroDelHilo.SoloUnaDescartada)]
    [InlineData(RastroDelHilo.SoloUnaPendiente)]
    [InlineData(RastroDelHilo.ConfirmadaAntesDeExistir)]
    [InlineData(RastroDelHilo.ConOtraPendiente)]
    [InlineData(RastroDelHilo.ConOtraDescartada)]
    [InlineData(RastroDelHilo.ConOtraConfirmada)]
    public async Task Sin_la_prueba_completa_de_que_el_hilo_es_solo_de_esta_Visita_no_se_atribuye_ningun_envio(RastroDelHilo rastro)
    {
        var centro = UnCentro();
        var hilo = new Conversacion("Acceso", _enCartera);
        var entrante = Mensaje(hilo, DireccionMensaje.Entrante, Peticion, "formulario-del-centro.pdf");
        Mensaje(hilo, DireccionMensaje.Saliente, Peticion.AddHours(1), "tc2.pdf");
        if (rastro is RastroDelHilo.ConfirmadaAntesDeExistir)
        {
            Sugerencia(entrante, ResolucionSugerencia.Confirmada);
            await Task.Delay(20);
        }

        var visita = UnaVisita(centro, 3, hilo, conRastro: false);
        if (rastro is not (RastroDelHilo.SinSuEvento or RastroDelHilo.SoloElEventoDeOtra))
            Evento(hilo, visita.Id);
        if (rastro is RastroDelHilo.ConElEventoDeOtra or RastroDelHilo.SoloElEventoDeOtra)
            Evento(hilo, Guid.NewGuid());
        if (rastro is RastroDelHilo.SoloUnaDescartada)
            Sugerencia(entrante, ResolucionSugerencia.Descartada);
        else if (rastro is RastroDelHilo.SoloUnaPendiente)
            Sugerencia(entrante, null);
        else if (rastro is not (RastroDelHilo.SinSugerencia or RastroDelHilo.ConfirmadaAntesDeExistir))
            Sugerencia(entrante, ResolucionSugerencia.ConfirmadaConEdicion);
        if (rastro is RastroDelHilo.ConfirmadaEnElMismoInstante)
            typeof(SugerenciaVisitaCorreo).GetProperty(nameof(SugerenciaVisitaCorreo.ResueltaEnUtc))!
                .SetValue(_comunicaciones.ListaSugerenciasVisitaCorreo.Single(), visita.CreadoEnUtc);
        if (rastro is RastroDelHilo.ConSuPaqueteYElReenviadoAMano or RastroDelHilo.ConDosPaquetesAutomaticos)
        {
            Mensaje(hilo, DireccionMensaje.Saliente, Peticion.AddHours(2), "paquete.zip",
                remitente: RemitentesSinEnvioReal.PaqueteAutomatico);
            Mensaje(hilo, DireccionMensaje.Saliente, Peticion.AddHours(3), "otro-paquete.zip",
                remitente: rastro is RastroDelHilo.ConDosPaquetesAutomaticos
                    ? RemitentesSinEnvioReal.PaqueteAutomatico : "gestora@buzon.test");
        }

        if (rastro is RastroDelHilo.ConOtraPendiente)
            Sugerencia(entrante, null);
        else if (rastro is RastroDelHilo.ConOtraDescartada)
            Sugerencia(entrante, ResolucionSugerencia.Descartada);
        else if (rastro is RastroDelHilo.ConOtraConfirmada)
            Sugerencia(entrante, ResolucionSugerencia.Confirmada);

        var conversacion = (await LeerAsync(centro.Id))!.UltimaVisita!.Conversacion!;

        var atribuible = rastro is RastroDelHilo.Completo or RastroDelHilo.ConfirmadaEnElMismoInstante
            or RastroDelHilo.ConSuPaqueteYElReenviadoAMano;
        conversacion.ConversacionId.Should().Be(hilo.Id);
        (conversacion.AdjuntosEnviados is not null).Should().Be(atribuible);
        conversacion.PrimerEntranteDelHiloUtc.Should().Be(atribuible ? Peticion : (DateTime?)null);
        if (rastro is RastroDelHilo.ConSuPaqueteYElReenviadoAMano)
            conversacion.AdjuntosEnviados!.Select(a => a.NombreArchivo).Should().Equal("tc2.pdf", "otro-paquete.zip");
    }

    private void Evento(Conversacion hilo, Guid visitaId) => _comunicaciones.ListaEventosConversacion.Add(
        new EventoConversacion(hilo.Id, TipoEventoConversacion.VisitaCreada, visitaId, DateTime.UtcNow));

    /// <param name="resolucion"><c>null</c>: sigue pendiente.</param>
    private void Sugerencia(Mensaje mensaje, ResolucionSugerencia? resolucion)
    {
        var sugerencia = new SugerenciaVisitaCorreo(mensaje.Id, null, null, null, "Piden una visita", 80, 0, 0);
        if (resolucion is { } resuelta)
            sugerencia.Resolver(resuelta);
        _comunicaciones.ListaSugerenciasVisitaCorreo.Add(sugerencia);
    }

    [Theory]
    [InlineData(20, false)]
    [InlineData(1, true)]
    [InlineData(-5, false)]
    public async Task Con_otra_Visita_en_el_hilo_no_se_atribuye_ningun_envio(int diasDeLaOtra, bool cancelada)
    {
        var centro = UnCentro();
        var hilo = new Conversacion("Acceso", _enCartera);
        Mensaje(hilo, DireccionMensaje.Entrante, Peticion, "formulario-del-centro.pdf");
        Mensaje(hilo, DireccionMensaje.Saliente, Peticion.AddHours(1), "tc2.pdf");
        var ultima = UnaVisita(centro, 3, hilo);
        var otra = UnaVisita(centro, diasDeLaOtra, hilo, conRastro: false);
        if (cancelada)
            otra.Cancelar(DateTime.UtcNow, null);

        var resultado = (await LeerAsync(centro.Id))!.UltimaVisita!;

        resultado.VisitaId.Should().Be(ultima.Id);
        resultado.Conversacion!.ConversacionId.Should().Be(hilo.Id);
        resultado.Conversacion.AdjuntosEnviados.Should().BeNull();
        resultado.Conversacion.PrimerEntranteDelHiloUtc.Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Con_el_hilo_vinculado_a_otro_no_se_atribuye_ningun_envio(bool elDeLaVisitaFueElAbsorbido)
    {
        var centro = UnCentro();
        var deLaVisita = new Conversacion("Acceso", _enCartera);
        var otro = Registrar(new Conversacion("Otra conversación", _enCartera));
        var (destino, origen) = elDeLaVisitaFueElAbsorbido ? (otro, deLaVisita) : (deLaVisita, otro);
        var entrante = Mensaje(destino, DireccionMensaje.Entrante, Peticion, "formulario-del-centro.pdf");
        Mensaje(destino, DireccionMensaje.Saliente, Peticion.AddHours(1), "tc2.pdf");
        UnaVisita(centro, 3, deLaVisita, pedidaEn: entrante);
        _comunicaciones.ListaEventosConversacion.Add(
            // Posterior a la creación de la Visita: así es como ConversacionAbribleDeVisita sigue el vínculo.
            new EventoConversacion(destino.Id, TipoEventoConversacion.ConversacionVinculada, origen.Id, DateTime.UtcNow.AddMinutes(1)));

        var conversacion = (await LeerAsync(centro.Id))!.UltimaVisita!.Conversacion!;

        conversacion.ConversacionId.Should().Be(destino.Id);
        conversacion.AdjuntosEnviados.Should().BeNull();
        conversacion.PrimerEntranteDelHiloUtc.Should().BeNull();
    }

    [Fact]
    public async Task Con_el_hilo_reabierto_tras_un_vinculo_anterior_a_la_Visita_se_enlaza_el_suyo_y_no_se_atribuye_nada()
    {
        var centro = UnCentro();
        var reabierto = new Conversacion("Acceso", _enCartera);
        var anterior = Registrar(new Conversacion("Donde fueron los mensajes de antes", _enCartera));
        _comunicaciones.ListaEventosConversacion.Add(new EventoConversacion(
            anterior.Id, TipoEventoConversacion.ConversacionVinculada, reabierto.Id, DateTime.UtcNow.AddDays(-30)));
        Mensaje(reabierto, DireccionMensaje.Entrante, Peticion, "formulario-del-centro.pdf");
        Mensaje(reabierto, DireccionMensaje.Saliente, Peticion.AddHours(1), "tc2.pdf");
        UnaVisita(centro, 3, reabierto);

        var conversacion = (await LeerAsync(centro.Id))!.UltimaVisita!.Conversacion!;

        conversacion.ConversacionId.Should().Be(reabierto.Id, "el vínculo se llevó otros mensajes, los de antes");
        conversacion.AdjuntosEnviados.Should().BeNull();
        conversacion.PrimerEntranteDelHiloUtc.Should().BeNull();
    }

    [Fact]
    public async Task La_ultima_Visita_lleva_sus_previstos_visibles_y_si_la_documentacion_se_gestiono()
    {
        var centro = UnCentro();
        var visita = UnaVisita(centro, 3);
        visita.MarcarDocumentacionGestionada(DateTime.UtcNow);
        var prevista = Trabajador.DeEmpresa(Guid.NewGuid(), "Ana", "García", "12345678Z");
        _trabajadores.ListaTrabajadores.Add(prevista);
        _visitas.Participantes.Add(new VisitaTrabajador(visita.Id, prevista.Id));
        var fueraDeAlcance = Trabajador.DeEmpresa(Guid.NewGuid(), "Luis", "Pérez", "87654321X");
        _trabajadores.ListaTrabajadores.Add(fueraDeAlcance);
        _visitas.Participantes.Add(new VisitaTrabajador(visita.Id, fueraDeAlcance.Id));

        var ultima = (await LeerAsync(centro.Id, trabajadoresVisibles: [prevista.Id]))!.UltimaVisita!;

        ultima.Trabajadores.Should().ContainSingle().Which.Should().Contain("García");
        ultima.DocumentacionGestionada.Should().BeTrue();
    }

    [Fact]
    public async Task Lo_que_no_se_guarda_no_consta_aunque_el_hilo_tenga_respuestas()
    {
        var centro = UnCentro();
        var hilo = new Conversacion("Acceso", _enCartera);
        Mensaje(hilo, DireccionMensaje.Entrante, Peticion.AddDays(1), "autorizacion.pdf");
        UnaVisita(centro, 3, hilo);

        var resultado = (await LeerAsync(centro.Id))!;

        resultado.TiempoHastaAutorizar.Should().BeNull();
        resultado.UltimaVisita!.DocumentosPedidos.Should().BeNull();
    }

    [Fact]
    public async Task La_ultima_Visita_es_la_terminada_no_cancelada_mas_reciente()
    {
        var centro = UnCentro();
        UnaVisita(centro, 20);
        var terminada = UnaVisita(centro, 10);
        UnaVisita(centro, 5).Cancelar(DateTime.UtcNow, null);
        UnaVisita(centro, -5);

        var resultado = (await LeerAsync(centro.Id))!;

        resultado.UltimaVisita!.VisitaId.Should().Be(terminada.Id);
        resultado.UltimaVisita.Conversacion.Should().BeNull("se creó a mano");
        resultado.Canales.Should().ContainSingle().Which.NombreContacto.Should().Be("Marta");
    }

    [Fact]
    public async Task Las_canceladas_recientes_no_tapan_la_ultima_Visita_realizada()
    {
        var centro = UnCentro();
        for (var i = 0; i < ObtenerVisitasAnterioresDeCentroQuery.Maximo; i++)
            UnaVisita(centro, 1).Cancelar(DateTime.UtcNow, null);
        var realizada = UnaVisita(centro, 10);

        (await LeerAsync(centro.Id))!.UltimaVisita!.VisitaId.Should().Be(realizada.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Las_Visitas_sin_hilo_abrible_no_ocultan_los_hilos_mas_antiguos(bool conHiloAjeno)
    {
        var centro = UnCentro();
        for (var i = 0; i < ObtenerVisitasAnterioresDeCentroQuery.Maximo; i++)
            UnaVisita(centro, 1, conHiloAjeno ? new Conversacion("De otra cartera", Guid.NewGuid()) : null);
        var antigua = UnaVisita(centro, 10, new Conversacion("Acceso", _enCartera));

        (await LeerAsync(centro.Id))!.UltimosHilos.Select(h => h.VisitaId).Should().Equal(antigua.Id);
    }

    [Fact]
    public async Task Los_ultimos_hilos_no_se_repiten_tienen_tope_y_dicen_si_la_Visita_se_cancelo()
    {
        var centro = UnCentro();
        var repetido = new Conversacion("Repetido", _enCartera);
        var reciente = UnaVisita(centro, 1, repetido);
        UnaVisita(centro, 2, repetido);
        var segundo = UnaVisita(centro, 3, new Conversacion("Segundo", _enCartera));
        segundo.Cancelar(DateTime.UtcNow, null);
        var tercero = UnaVisita(centro, 4, new Conversacion("Tercero", _enCartera));
        UnaVisita(centro, 5, new Conversacion("Cuarto", _enCartera));

        var resultado = (await LeerAsync(centro.Id))!;

        resultado.UltimosHilos.Select(h => (h.VisitaId, h.EstaCancelada))
            .Should().Equal((reciente.Id, false), (segundo.Id, true), (tercero.Id, false));
    }

    [Theory]
    [InlineData("Cliente", true)]
    [InlineData("GestorCae", false)]
    public async Task Quien_no_puede_abrir_ningun_hilo_no_recorre_el_historial(string rol, bool comunicacionesAbiertas)
    {
        var centro = UnCentro();
        for (var i = 0; i <= ObtenerVisitasAnterioresDeCentroQuery.Maximo; i++)
            UnaVisita(centro, 1 + i, new Conversacion("Acceso", _enCartera));

        var resultado = (await LeerAsync(centro.Id, rol: rol, comunicacionesAbiertas: comunicacionesAbiertas))!;

        resultado.UltimosHilos.Should().BeEmpty();
        resultado.UltimaVisita!.Conversacion.Should().BeNull("la Visita se ve, su hilo no");
        _visitas.LecturasDeVisitas.Should().Be(1, "solo la de la última Visita");
    }

    private sealed class MediadorDeLasLecturas(
        ObtenerCanalesGestionDeCentroQueryHandler canales, ObtenerVisitasAnterioresDeCentroQueryHandler visitas,
        Action alLeer) : ISender
    {
        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            alLeer();
            return (TResponse)(request switch
            {
                ObtenerCanalesGestionDeCentroQuery q => (object)await canales.Handle(q, cancellationToken),
                ObtenerVisitasAnterioresDeCentroQuery q => await visitas.Handle(q, cancellationToken),
                _ => throw new NotSupportedException()
            });
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class Memoria(Action alDescartar) : IInvalidadorAlcance, IMemoPorContexto
    {
        public void Invalidar() => alDescartar();
    }

    /// <summary>Sin sesión seleccionada salvo que la prueba diga otra cosa. La memo falla: esta consulta no puede usarla.</summary>
    private sealed class SesionDePrueba(Action alRevalidar) : ISesionPrivilegiadaActual, ICoordenadaSesionPrivilegiada
    {
        private int _revalidaciones;

        public bool HaySeleccionada { get; set; }

        /// <summary>Si la sesión resuelve en la revalidación número n (la primera es la 1).</summary>
        public Func<int, bool> Vigente { get; set; } = _ => true;

        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("La memo de la Sesión Privilegiada no decide esta lectura.");

        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default)
        {
            alRevalidar();
            return Task.FromResult<SesionPrivilegiadaActiva?>(Vigente(++_revalidaciones)
                ? new SesionPrivilegiadaActiva(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), CapacidadPrivilegio.SoporteLectura, null)
                : null);
        }
    }

    private sealed class SoloInboundVariable : ITenantSoloInbound
    {
        public bool Valor { get; set; }
        public Task<bool> EsSoloInboundAsync(Guid tenantId, CancellationToken cancellationToken = default) => Task.FromResult(Valor);
    }

    /// <summary>Como <c>AlcanceDatosService</c>: dentro de una petición de Outbound cerrada al solo Inbound, ningún Centro.</summary>
    private sealed class AlcanceConCriterioDeOutbound(ICriterioDeOutbound criterio, Guid clienteId, Guid centroId)
        : AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [clienteId], centroIdsVisibles: [centroId]),
            IAlcanceDatosService
    {
        public new async Task<IReadOnlyList<Guid>?> ObtenerCentroIdsVisiblesAsync(CancellationToken cancellationToken = default) =>
            AmbitoPeticionOutbound.Activo && await criterio.CierraPorSoloInboundAsync(PapelActivo.TenantDeOrigen, cancellationToken)
                ? []
                : await base.ObtenerCentroIdsVisiblesAsync(cancellationToken);
    }

    private sealed class Modulo(bool abierto) : IDisponibilidadComunicaciones
    {
        public bool EstaActivo => abierto;
    }

    private sealed class VisitasFalsas : IVisitasQueryContext
    {
        public List<Visita> Lista { get; } = [];
        public List<VisitaTrabajador> Participantes { get; } = [];
        public int LecturasDeVisitas { get; private set; }
        public IQueryable<Visita> Visitas
        {
            get
            {
                LecturasDeVisitas++;
                return new TestAsyncQueryable<Visita>(Lista.AsQueryable());
            }
        }
        public IQueryable<VisitaTrabajador> VisitasTrabajadores =>
            new TestAsyncQueryable<VisitaTrabajador>(Participantes.AsQueryable());
    }
}
