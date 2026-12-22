using CaeManager.Application.Centros.Queries.ObtenerCanalesGestionDeCentro;
using CaeManager.Application.Visitas.Queries.ObtenerComoSeEntraEnCentro;
using CaeManager.Application.Common;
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
using CaeManager.Domain.Visitas;
using FluentAssertions;
using MediatR;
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
    private readonly VisitasFalsas _visitas = new();
    private readonly Guid _enCartera = Guid.NewGuid();

    private Centro UnCentro()
    {
        var centro = new Centro(Guid.NewGuid(), Guid.NewGuid(), "Planta norte");
        _centros.ListaCentros.Add(centro);
        _centros.ListaCanalesGestionDocumental.Add(
            CanalGestionDocumental.PorEmail(centro.Id, "Acceso", "cae@ejemplo.test", "Marta"));
        return centro;
    }

    private Visita UnaVisita(Centro centro, int diasAtras, Conversacion? origen = null)
    {
        var dia = DiaDeNegocio.Hoy().AddDays(-diasAtras);
        var visita = new Visita(centro.Id, dia, dia, null);
        if (origen is not null)
        {
            visita.RegistrarOrigenSolicitud(origen.Id, Peticion);
            if (!_comunicaciones.ListaConversaciones.Contains(origen))
                _comunicaciones.ListaConversaciones.Add(origen);
        }

        _visitas.Lista.Add(visita);
        return visita;
    }

    private void Mensaje(Conversacion conversacion, DireccionMensaje direccion, DateTime fechaUtc, string fichero,
        bool automatico = false, bool incrustado = false)
    {
        var mensaje = conversacion.AgregarMensaje(direccion, CanalConversacion.Correo, "alguien@ejemplo.test", "<p>Hola</p>",
            fechaUtc, esAutomatico: automatico);
        _comunicaciones.ListaMensajes.Add(mensaje);
        _comunicaciones.ListaAdjuntosMensaje.Add(
            new AdjuntoMensaje(mensaje.Id, fichero, "application/pdf", 10, $"adjuntos/{fichero}", incrustado));
    }

    private Task<ComoSeEntraEnCentroDto?> LeerAsync(
        Guid centroId, IReadOnlyList<Guid>? centrosVisibles = null, IReadOnlyList<Guid>? clientesVisibles = null)
    {
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            clienteIdsVisibles: clientesVisibles ?? [_enCartera], centroIdsVisibles: centrosVisibles ?? [centroId]);
        var mediador = new MediadorDeLasLecturas(
            new ObtenerCanalesGestionDeCentroQueryHandler(_centros, _proveedores, alcance),
            new ObtenerVisitasAnterioresDeCentroQueryHandler(_visitas, new TrabajadoresQueryContextFalso(), alcance,
                _comunicaciones, _integraciones, new CurrentUserServiceFalso(Guid.NewGuid(), "GestorCae"),
                new TenantActualFijo(Guid.NewGuid()), new ModuloAbierto(), PoliticaNotaInternaPruebas.Con("GestorCae")));

        return new ObtenerComoSeEntraEnCentroQueryHandler(mediador, _centros, _visitas, _comunicaciones, alcance)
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
    public async Task Del_hilo_que_quien_consulta_no_puede_abrir_no_sale_ni_el_enlace_ni_lo_enviado()
    {
        var centro = UnCentro();
        var hilo = new Conversacion("Acceso de otra cartera", Guid.NewGuid());
        Mensaje(hilo, DireccionMensaje.Saliente, Peticion.AddHours(1), "tc2.pdf");
        var visita = UnaVisita(centro, 3, hilo);

        var resultado = await LeerAsync(centro.Id);

        resultado!.UltimaVisita!.VisitaId.Should().Be(visita.Id, "la Visita se ve en Centro 360 aunque el hilo no");
        resultado.UltimaVisita.Correo.Should().BeNull();
        resultado.UltimosHilos.Should().BeEmpty();
    }

    [Fact]
    public async Task De_la_ultima_Visita_salen_la_peticion_y_solo_lo_que_se_envio_desde_ella()
    {
        var centro = UnCentro();
        var hilo = new Conversacion("Acceso", _enCartera);
        Mensaje(hilo, DireccionMensaje.Saliente, Peticion.AddDays(-30), "de-antes.pdf");
        Mensaje(hilo, DireccionMensaje.Entrante, Peticion, "formulario-del-centro.pdf");
        Mensaje(hilo, DireccionMensaje.Saliente, Peticion.AddHours(1), "tc2.pdf");
        Mensaje(hilo, DireccionMensaje.Saliente, Peticion.AddHours(1), "firma.png", incrustado: true);
        Mensaje(hilo, DireccionMensaje.Saliente, Peticion.AddHours(2), "acuse.pdf", automatico: true);
        UnaVisita(centro, 3, hilo);

        var ultima = (await LeerAsync(centro.Id))!.UltimaVisita!;

        ultima.Correo!.ConversacionId.Should().Be(hilo.Id);
        ultima.Correo.SolicitadaEnUtc.Should().Be(Peticion);
        ultima.Correo.AdjuntosEnviados.Should().Equal(new AdjuntoEnviadoDto("tc2.pdf", Peticion.AddHours(1)));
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
        resultado.UltimaVisita.Correo.Should().BeNull("se creó a mano");
        resultado.Canales.Should().ContainSingle().Which.NombreContacto.Should().Be("Marta");
    }

    [Fact]
    public async Task Los_ultimos_hilos_no_se_repiten_y_tienen_tope()
    {
        var centro = UnCentro();
        var repetido = new Conversacion("Repetido", _enCartera);
        var reciente = UnaVisita(centro, 1, repetido);
        UnaVisita(centro, 2, repetido);
        var segundo = UnaVisita(centro, 3, new Conversacion("Segundo", _enCartera));
        var tercero = UnaVisita(centro, 4, new Conversacion("Tercero", _enCartera));
        UnaVisita(centro, 5, new Conversacion("Cuarto", _enCartera));

        var resultado = (await LeerAsync(centro.Id))!;

        resultado.UltimosHilos.Select(h => h.VisitaId).Should().Equal(reciente.Id, segundo.Id, tercero.Id);
    }

    private sealed class MediadorDeLasLecturas(
        ObtenerCanalesGestionDeCentroQueryHandler canales, ObtenerVisitasAnterioresDeCentroQueryHandler visitas) : ISender
    {
        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            (TResponse)(request switch
            {
                ObtenerCanalesGestionDeCentroQuery q => (object)await canales.Handle(q, cancellationToken),
                ObtenerVisitasAnterioresDeCentroQuery q => await visitas.Handle(q, cancellationToken),
                _ => throw new NotSupportedException()
            });

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class ModuloAbierto : IDisponibilidadComunicaciones
    {
        public bool EstaActivo => true;
    }

    private sealed class VisitasFalsas : IVisitasQueryContext
    {
        public List<Visita> Lista { get; } = [];
        public IQueryable<Visita> Visitas => new TestAsyncQueryable<Visita>(Lista.AsQueryable());
        public IQueryable<VisitaTrabajador> VisitasTrabajadores =>
            new TestAsyncQueryable<VisitaTrabajador>(new List<VisitaTrabajador>().AsQueryable());
    }
}
