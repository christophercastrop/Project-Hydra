using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionPorId;
using CaeManager.Application.Comunicaciones.Queries.ObtenerNotasInternasConversacion;
using CaeManager.Application.Comunicaciones.Queries.ObtenerRecordatorioPropuestoConversacion;
using CaeManager.Application.Comunicaciones.Queries.ObtenerRepartoAdjuntos;
using CaeManager.Application.DependencyInjection;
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
using CaeManager.Domain.Visitas;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Comunicaciones;

/// <summary>
/// Las cuatro consultas que abren una conversación por su Id deciden el acceso y leen lo que cuelga de ella dentro de la misma
/// instantánea (<see cref="LecturaConVisibilidad"/>). Aquí se fija que pasan por la pieza y que obedecen su «sin acceso»; que
/// lo confirmado a mitad de la lectura no sale lo prueba <c>QueHayQueHacerBajoRlsTests</c> sobre PostgreSQL.
/// </summary>
public class LecturasDeConversacionEnUnaInstantaneaTests
{
    private readonly ComunicacionesQueryContextFalso _comunicaciones = new();
    private readonly SesionVariable _sesion = new();
    private readonly AlcanceDatosServiceFalso _alcance = new();
    private readonly Conversacion _conversacion = new("Documentación pendiente", clienteId: null, empresaId: Guid.NewGuid());

    public LecturasDeConversacionEnUnaInstantaneaTests()
    {
        var ahora = DateTime.UtcNow;
        var mensaje = _conversacion.AgregarMensaje(
            DireccionMensaje.Entrante, CanalConversacion.Correo, "obra@empresa.example", "<p>Adjunto el TC2</p>", ahora.AddDays(-11), "ext-1");
        _conversacion.CambiarEstado(EstadoConversacion.EsperandoRespuestaExterna, ahora.AddDays(-10)).EsExitoso.Should().BeTrue();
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
    public async Task Decide_el_acceso_y_lee_en_una_sola_instantanea(Consulta consulta)
    {
        (await ElementosLeidosAsync(consulta)).Should().Be(1, "control: con acceso, la consulta lee lo sembrado");

        _comunicaciones.InstantaneasAbiertas.Should().Be(1);
        _comunicaciones.ConsultasFueraDeInstantanea.Should().Be(0);
    }

    [Theory]
    [InlineData(Consulta.Detalle)]
    [InlineData(Consulta.NotasInternas)]
    [InlineData(Consulta.RepartoDeAdjuntos)]
    [InlineData(Consulta.RecordatorioPropuesto)]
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
        RecordatorioPropuesto
    }

    /// <summary>Los elementos sembrados que devuelve la consulta; 0 si responde como a quien no tiene acceso.</summary>
    private async Task<int> ElementosLeidosAsync(Consulta consulta)
    {
        var pieza = new LecturaConVisibilidad(_comunicaciones, new InvalidadorAlcanceInerte(), [], _sesion, _sesion);
        var id = _conversacion.Id;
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
                        _comunicaciones, _alcance, new CurrentUserServiceFalso(Guid.NewGuid(), "GestorCae"), _sesion, pieza)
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
