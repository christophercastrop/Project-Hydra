using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Comunicaciones;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Visitas;
using CaeManager.Application.Visitas.Queries.ConvieneComprobarPaqueteDeVisita;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Visitas;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Visitas;

/// <summary>Solo se calla lo que consta: el paquete está en el hilo y no puede ser de otra Visita, o no hacía falta.</summary>
public class ConvieneComprobarPaqueteDeVisitaQueryTests
{
    private readonly CentrosQueryContextFalso _centros = new();
    private readonly ComunicacionesQueryContextFalso _comunicaciones = new();
    private readonly VisitasFalsas _visitas = new();
    private readonly Centro _centro = new(Guid.NewGuid(), Guid.NewGuid(), "Planta norte");
    private readonly Conversacion _hilo = new("Solicitud de visita", Guid.NewGuid());
    private readonly Visita _visita;

    public ConvieneComprobarPaqueteDeVisitaQueryTests()
    {
        _centros.ListaCentros.Add(_centro);
        Mensaje(DireccionMensaje.Entrante, "obra@ejemplo.test", DateTime.UtcNow.AddHours(-2));
        _visita = UnaVisita(_hilo);
    }

    private Visita UnaVisita(Conversacion? origen)
    {
        var visita = new Visita(_centro.Id, DiaDeNegocio.Hoy(), DiaDeNegocio.Hoy(), null);
        if (origen is not null)
            visita.RegistrarOrigenSolicitud(origen.Id, DateTime.UtcNow.AddHours(-2));
        _visitas.Lista.Add(visita);
        return visita;
    }

    private void Mensaje(DireccionMensaje direccion, string remitente, DateTime fechaUtc) =>
        _comunicaciones.ListaMensajes.Add(_hilo.AgregarMensaje(direccion, CanalConversacion.Correo, remitente, "<p>Hola</p>", fechaUtc));

    private void Paquete(int minutosDespuesDeCrearla = 1) => Mensaje(
        DireccionMensaje.Saliente, RemitentesSinEnvioReal.PaqueteAutomatico, _visita.CreadoEnUtc.AddMinutes(minutosDespuesDeCrearla));

    private Task<bool> LeerAsync(Visita? visita = null, AlcanceDatosServiceFalso? alcance = null) =>
        new ConvieneComprobarPaqueteDeVisitaQueryHandler(
                new EstadoDelEnvioDeVisita(_visitas, _centros, _comunicaciones), alcance ?? new AlcanceDatosServiceFalso(tieneAccesoTotal: true))
            .Handle(new ConvieneComprobarPaqueteDeVisitaQuery((visita ?? _visita).Id), CancellationToken.None);

    [Fact]
    public async Task Sin_el_paquete_en_el_hilo_conviene_comprobarlo() => (await LeerAsync()).Should().BeTrue();

    [Fact]
    public async Task Con_el_paquete_en_el_hilo_no_hace_falta()
    {
        Paquete();

        (await LeerAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Un_paquete_anterior_a_la_Visita_no_es_el_suyo()
    {
        Paquete(minutosDespuesDeCrearla: -1);

        (await LeerAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task Otra_respuesta_o_un_correo_que_dice_venir_del_mismo_remitente_no_son_el_paquete()
    {
        Mensaje(DireccionMensaje.Saliente, "gestor@ejemplo.test", _visita.CreadoEnUtc.AddMinutes(1));
        Mensaje(DireccionMensaje.Entrante, RemitentesSinEnvioReal.PaqueteAutomatico, _visita.CreadoEnUtc.AddMinutes(1));

        (await LeerAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task Con_otra_Visita_del_mismo_hilo_no_se_sabe_de_cual_es_el_paquete()
    {
        Paquete();
        UnaVisita(_hilo);

        (await LeerAsync()).Should().BeTrue();
    }

    /// <summary>El hilo que se unió pudo traer el paquete de su propia Visita, que conserva su conversación de origen.</summary>
    [Fact]
    public async Task Si_se_le_unio_otra_conversacion_no_se_sabe_de_cual_es_el_paquete()
    {
        Paquete();
        _comunicaciones.ListaEventosConversacion.Add(new EventoConversacion(
            _hilo.Id, TipoEventoConversacion.ConversacionVinculada, Guid.NewGuid(), DateTime.UtcNow));

        (await LeerAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task De_una_Visita_cancelada_no_se_recuerda()
    {
        _visita.Cancelar(DateTime.UtcNow, null);

        (await LeerAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Si_se_creo_sin_su_conversacion_no_se_recuerda() => (await LeerAsync(UnaVisita(null))).Should().BeFalse();

    [Fact]
    public async Task Con_la_documentacion_gestionada_no_se_recuerda()
    {
        _visita.MarcarDocumentacionGestionada(DateTime.UtcNow);

        (await LeerAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task En_un_Centro_que_no_pide_documentacion_no_se_recuerda()
    {
        _centro.EstablecerGestionCae(ModalidadGestionCae.SinGestionCae);

        (await LeerAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task De_una_Visita_fuera_del_alcance_no_se_dice_nada() =>
        (await LeerAsync(alcance: new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: [Guid.NewGuid()]))).Should().BeFalse();

    private sealed class VisitasFalsas : IVisitasQueryContext
    {
        public List<Visita> Lista { get; } = [];
        public IQueryable<Visita> Visitas => new TestAsyncQueryable<Visita>(Lista.AsQueryable());
        public IQueryable<VisitaTrabajador> VisitasTrabajadores => new TestAsyncQueryable<VisitaTrabajador>(new List<VisitaTrabajador>().AsQueryable());
    }
}
