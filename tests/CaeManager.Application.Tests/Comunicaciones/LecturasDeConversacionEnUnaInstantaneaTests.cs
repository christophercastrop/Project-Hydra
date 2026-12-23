using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.AlertasCriticas;
using CaeManager.Application.Comunicaciones.Deteccion;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionPorId;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversaciones;
using CaeManager.Application.Comunicaciones.Queries.ObtenerMensajesBuzonPersonal;
using CaeManager.Application.Comunicaciones.Queries.ObtenerNotasInternasConversacion;
using CaeManager.Application.Comunicaciones.Queries.ObtenerRecordatorioPropuestoConversacion;
using CaeManager.Application.Comunicaciones.Queries.ObtenerRepartoAdjuntos;
using CaeManager.Application.DependencyInjection;
using CaeManager.Application.Gestiones;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Inbound.ContratosAcceso;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.Proyectos;
using CaeManager.Application.Tests.Reclamaciones;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Application.Visitas;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Gestiones;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Visitas;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Comunicaciones;

/// <summary>
/// Las consultas que devuelven texto de una conversación (el detalle, sus notas, el reparto de sus adjuntos, su recordatorio, su
/// alerta crítica, la bandeja y el buzón personal) deciden el acceso y leen dentro de la misma instantánea
/// (<see cref="LecturaConVisibilidad"/>). Aquí se fija que ninguna lee de la conversación ni de lo que sale de ella fuera de la
/// instantánea, y que obedecen el «sin acceso» de la pieza; que lo confirmado a mitad de la lectura no sale lo prueba
/// <c>QueHayQueHacerBajoRlsTests</c> sobre PostgreSQL.
/// </summary>
public class LecturasDeConversacionEnUnaInstantaneaTests
{
    private readonly ComunicacionesQueryContextFalso _comunicaciones = new();
    private readonly SesionVariable _sesion = new();
    private readonly AlcanceDatosServiceFalso _alcance = new();
    private readonly Conversacion _conversacion = new("Documentación pendiente", clienteId: null, empresaId: Guid.NewGuid());
    private readonly Guid _usuario = Guid.NewGuid();
    private readonly IntegracionesQueryContextFalso _integraciones = new();
    private readonly AlertasEnMemoria _alertas;

    public LecturasDeConversacionEnUnaInstantaneaTests()
    {
        var ahora = DateTime.UtcNow;
        var mensaje = _conversacion.AgregarMensaje(
            DireccionMensaje.Entrante, CanalConversacion.Correo, "obra@empresa.example", "<p>Adjunto el TC2</p>", ahora.AddDays(-11), "ext-1");
        _conversacion.CambiarEstado(EstadoConversacion.EsperandoRespuestaExterna, ahora.AddDays(-10)).EsExitoso.Should().BeTrue();
        var buzonPersonal = new ConexionIntegracion("yo@operador.example", "Buzón personal", gestorPropietarioId: _usuario);
        _integraciones.ConexionesLista.Add(buzonPersonal);
        _conversacion.AsociarConexion(buzonPersonal.Id, "hilo-1");
        _alertas = new AlertasEnMemoria(
            _comunicaciones, new AlertaCriticaConversacion(mensaje, "Nos cita la Inspección", "inspección", Guid.NewGuid(), ahora));
        _comunicaciones.ListaConversaciones.Add(_conversacion);
        _comunicaciones.ListaMensajes.Add(mensaje);
        _comunicaciones.ListaAdjuntosMensaje.Add(new AdjuntoMensaje(mensaje.Id, "tc2.pdf", "application/pdf", 2, "clave"));
        _comunicaciones.ListaNotasInternasConversacion.Add(
            new NotaInternaConversacion(_conversacion.Id, Guid.NewGuid(), "Llamar antes de las 10.", ahora));
        _comunicaciones.ListaPropuestasRecordatorioConversacion.Add(
            PropuestaRecordatorioConversacion.ProponerSiCorresponde(_conversacion, ahora, new CalendarioLaboralOperadorCae([]))!);
    }

    [Theory]
    [InlineData(Consulta.Detalle)]
    [InlineData(Consulta.NotasInternas)]
    [InlineData(Consulta.RepartoDeAdjuntos)]
    [InlineData(Consulta.RecordatorioPropuesto)]
    [InlineData(Consulta.AlertaCritica)]
    [InlineData(Consulta.Bandeja)]
    [InlineData(Consulta.BuzonPersonal)]
    public async Task Decide_el_acceso_y_lee_en_una_sola_instantanea(Consulta consulta)
    {
        (await ElementosLeidosAsync(consulta)).Should().Be(1, "control: con acceso, la consulta lee lo sembrado");

        _comunicaciones.InstantaneasAbiertas.Should().Be(1);
        _comunicaciones.ConsultasFueraDeInstantanea.Should().Be(0);
        _alertas.LecturasFueraDeInstantanea.Should().Be(0);
    }

    [Theory]
    [InlineData(Consulta.Detalle)]
    [InlineData(Consulta.NotasInternas)]
    [InlineData(Consulta.RepartoDeAdjuntos)]
    [InlineData(Consulta.RecordatorioPropuesto)]
    [InlineData(Consulta.AlertaCritica)]
    [InlineData(Consulta.Bandeja)]
    [InlineData(Consulta.BuzonPersonal)]
    public async Task Con_una_Sesion_Privilegiada_seleccionada_que_ya_no_resuelve_no_lee_nada(Consulta consulta)
    {
        _sesion.HaySeleccionada = true;

        (await ElementosLeidosAsync(consulta)).Should().Be(0);

        _comunicaciones.InstantaneasAbiertas.Should().Be(1, "control: la revalidación va dentro de la instantánea");
    }

    public enum Consulta
    {
        Detalle,
        NotasInternas,
        RepartoDeAdjuntos,
        RecordatorioPropuesto,
        AlertaCritica,
        Bandeja,
        BuzonPersonal
    }

    /// <summary>Los elementos sembrados que devuelve la consulta; 0 si responde como a quien no tiene acceso.</summary>
    private async Task<int> ElementosLeidosAsync(Consulta consulta)
    {
        var pieza = new LecturaConVisibilidad(_comunicaciones, new InvalidadorAlcanceInerte(), [], _sesion, _sesion, MemoriasDePrueba.Crear());
        var id = _conversacion.Id;
        var gestorCae = new CurrentUserServiceFalso(_usuario, "GestorCae");
        switch (consulta)
        {
            case Consulta.Detalle:
                var detalle = await new ObtenerConversacionPorIdQueryHandler(
                        new CentrosQueryContextFalso(), _comunicaciones, new TrabajadoresQueryContextFalso(),
                        new TiposDocumentoQueryContextFalso(), new SinVisitas(),
                        ApplicationServiceCollectionExtensions.CrearLectorDocumentosLegibles(
                            new DocumentosQueryContextFalso(), new ProyectosQueryContextFalso(), _alcance),
                        new EmpresasQueryContextFalso(), new ReclamacionesQueryContextFalso(), _alcance, new SanitizadorIdentidad(),
                        // Sin Cliente empresarial el detalle no propone vinculación: el motor no se usa.
                        motorCoincidencia: null!, PoliticaNotaInternaPruebas.Con("GestorCae"), pieza)
                    .Handle(new ObtenerConversacionPorIdQuery(id), CancellationToken.None);
                return detalle?.Mensajes.Count ?? 0;
            case Consulta.NotasInternas:
                return (await new ObtenerNotasInternasConversacionQueryHandler(
                        _comunicaciones, _alcance, gestorCae, _sesion, pieza)
                    .Handle(new ObtenerNotasInternasConversacionQuery(id), CancellationToken.None)).Count;
            case Consulta.RepartoDeAdjuntos:
                return (await new ObtenerRepartoAdjuntosQueryHandler(
                        _comunicaciones, _alcance, new PoliticaNotaInternaFalsa(true), new DocumentosQueryContextFalso(),
                        new ProyectosQueryContextFalso(), _sesion, pieza)
                    .Handle(new ObtenerRepartoAdjuntosQuery(id), CancellationToken.None)).Count;
            case Consulta.RecordatorioPropuesto:
                var recordatorio = await new ObtenerRecordatorioPropuestoConversacionQueryHandler(_comunicaciones, _alcance, pieza)
                    .Handle(new ObtenerRecordatorioPropuestoConversacionQuery(id), CancellationToken.None);
                return recordatorio?.Destinatario is null ? 0 : 1;
            case Consulta.AlertaCritica:
                // Un Gestor CAE no resuelve alertas: el directorio no se consulta.
                var acceso = new AccesoAlertaCritica(gestorCae, _sesion, new TenantActualFijoFalso(), _comunicaciones, _alcance, directorio: null!);
                return await new ObtenerAlertaCriticaQueryHandler(_alertas, acceso, pieza)
                    .Handle(new ObtenerAlertaCriticaQuery(id), CancellationToken.None) is null ? 0 : 1;
            case Consulta.Bandeja:
                return (await new ObtenerConversacionesQueryHandler(
                        new EmpresasQueryContextFalso(), _comunicaciones, _integraciones, new CentrosQueryContextFalso(),
                        new SinGestiones(), new SinVisitas(), _alcance, gestorCae, new TenantActualFijoFalso(), pieza)
                    .Handle(new ObtenerConversacionesQuery(), CancellationToken.None)).Elementos.Count;
            case Consulta.BuzonPersonal:
                return (await new ObtenerMensajesBuzonPersonalQueryHandler(
                        _integraciones, _comunicaciones, new ProveedoresPlataformaCaeQueryContextFalso(), gestorCae, pieza)
                    .Handle(new ObtenerMensajesBuzonPersonalQuery(), CancellationToken.None)).Count;
            default:
                throw new ArgumentOutOfRangeException(nameof(consulta));
        }
    }

    /// <summary>Con selección, la sesión ya no resuelve: cerrada, vencida o con la concesión revocada.</summary>
    private sealed class SesionVariable : ISesionPrivilegiadaActual, ICoordenadaSesionPrivilegiada
    {
        public bool HaySeleccionada { get; set; }

        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(null);

        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(null);
    }

    /// <summary>La alerta de la conversación; cuenta las lecturas hechas sin la instantánea abierta.</summary>
    private sealed class AlertasEnMemoria(ComunicacionesQueryContextFalso comunicaciones, AlertaCriticaConversacion alerta) : IAlertaCriticaRepository
    {
        public int LecturasFueraDeInstantanea { get; private set; }

        public Task<AlertaCriticaConversacion?> ObtenerVigentePorConversacionAsync(Guid conversacionId, CancellationToken cancellationToken)
        {
            if (!comunicaciones.DentroDeInstantanea) LecturasFueraDeInstantanea++;
            return Task.FromResult(alerta.ConversacionId == conversacionId ? alerta : null);
        }

        public Task<AlertaCriticaConversacion?> ObtenerPendientePorConversacionAsync(Guid conversacionId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<AlertaCriticaConversacion?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken) => throw new NotSupportedException();
        public void Agregar(AlertaCriticaConversacion otra) => throw new NotSupportedException();
    }

    private sealed class SinGestiones : IGestionesQueryContext
    {
        public IQueryable<Gestion> Gestiones => new TestAsyncQueryable<Gestion>(Array.Empty<Gestion>().AsQueryable());
        public IQueryable<GestionAutomatica> GestionesAutomaticas => throw new NotSupportedException();
        public IQueryable<PasoGestionAutomatica> PasosGestionAutomatica => throw new NotSupportedException();
    }

    private sealed class SinVisitas : IVisitasQueryContext
    {
        public IQueryable<Visita> Visitas => new TestAsyncQueryable<Visita>(Array.Empty<Visita>().AsQueryable());
        public IQueryable<VisitaTrabajador> VisitasTrabajadores => throw new NotSupportedException();
    }

    private sealed class SanitizadorIdentidad : ISanitizadorHtmlService
    {
        public string Sanear(string? html) => html ?? string.Empty;
    }
}
