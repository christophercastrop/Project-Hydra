using System.Reflection;
using CaeManager.Application.Centros;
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
using CaeManager.Application.Documentos;
using CaeManager.Application.Empresas;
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
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores;
using CaeManager.Application.Visitas;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Gestiones;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Trabajadores;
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

    /// <summary>
    /// Un hilo sin sugerencias, eventos ni Documentos no tiene nada que nombrar: el detalle no pregunta por Centros, Trabajadores,
    /// tipos de documento ni Visitas (tocar cualquiera de esos cuatro contextos, que son nulos, rompería la prueba).
    /// </summary>
    [Fact]
    public async Task El_detalle_no_consulta_nombres_cuando_no_hay_nada_que_nombrar()
    {
        var detalle = await Detalle(centros: null!, trabajadores: null!, tipos: null!, visitas: null!,
                new EmpresasQueryContextFalso(), new DocumentosQueryContextFalso())
            .Handle(new ObtenerConversacionPorIdQuery(_conversacion.Id), CancellationToken.None);

        detalle!.Mensajes.Should().ContainSingle();
        detalle.DocumentosCitados.Should().BeEmpty();
    }

    /// <summary>
    /// El tipo de documento y el Trabajador que salen a la vez en una sugerencia y en un Documento citado se leen una vez, y el
    /// nombre del Cliente empresarial llega con la conversación. Lo que se devuelve lleva los mismos nombres.
    /// </summary>
    [Fact]
    public async Task El_detalle_no_lee_dos_veces_el_mismo_nombre()
    {
        var ahora = DateTime.UtcNow;
        var cliente = Empresa.CrearComoContraparte("Obras Ficticias", "B12345674");
        var trabajador = Trabajador.DeEmpresa(cliente.Id, "Ana", "García", "77189989B");
        var tipo = new TipoDocumento("Aptitud médica", vigenciaMeses: null, aplicaVencimientoAutomatico: false,
            orden: 1, AmbitoAplicacion.Trabajador, RequisitoDocumental.Si);
        var vigencia = VigenciaDocumento.VenceEl(new DateOnly(2027, 1, 1));
        var delTrabajador = Documento.DeTrabajador(trabajador.Id, tipo.Id, new DateOnly(2026, 1, 1), vigencia, "a", null);
        var delCliente = Documento.DeEmpresa(cliente.Id, tipo.Id, new DateOnly(2026, 1, 1), vigencia, "b", null);
        var conversacion = new Conversacion("Renovación", clienteId: cliente.Id);
        var mensaje = conversacion.AgregarMensaje(
            DireccionMensaje.Entrante, CanalConversacion.Correo, "obra@empresa.example", "<p>Renovado</p>", ahora.AddDays(-1), "ext-2");
        var sugerencia = new SugerenciaGestionCorreo(mensaje.Id, "Falta la aptitud.", 80);
        _comunicaciones.ListaConversaciones.Add(conversacion);
        _comunicaciones.ListaMensajes.Add(mensaje);
        _comunicaciones.ListaSugerenciasGestionCorreo.Add(sugerencia);
        _comunicaciones.ListaDetallesSugerenciaGestionCorreo.Add(
            new DetalleSugerenciaGestionCorreo(sugerencia.Id, trabajador.Id, tipo.Id, 90, 90));
        foreach (var documento in new[] { delTrabajador, delCliente })
            _comunicaciones.ListaEventosConversacion.Add(
                new EventoConversacion(conversacion.Id, TipoEventoConversacion.DocumentoActualizado, documento.Id, ahora));
        var (trabajadores, lecturasDeTrabajadores) = Contado<ITrabajadoresQueryContext>.Sobre(
            new TrabajadoresQueryContextFalso { ListaTrabajadores = { trabajador } });
        var (tipos, lecturasDeTipos) = Contado<ITiposDocumentoQueryContext>.Sobre(
            new TiposDocumentoQueryContextFalso { ListaTiposDocumento = { tipo } });
        var (empresas, lecturasDeEmpresas) = Contado<IEmpresasQueryContext>.Sobre(
            new EmpresasQueryContextFalso { ListaEmpresas = { cliente } });

        var detalle = await Detalle(centros: null!, trabajadores, tipos, visitas: null!, empresas,
                new DocumentosQueryContextFalso { ListaDocumentos = { delTrabajador, delCliente } })
            .Handle(new ObtenerConversacionPorIdQuery(conversacion.Id), CancellationToken.None);

        detalle!.Eventos.Select(e => e.Descripcion).Should().BeEquivalentTo(
            "Se ha actualizado el documento Aptitud médica de Ana García.",
            "Se ha actualizado el documento Aptitud médica de Obras Ficticias.");
        detalle.Mensajes.Single().SugerenciasGestion.Should().ContainSingle()
            .Which.Should().Match<SugerenciaGestionDetalleDto>(
                s => s.TrabajadorNombre == "Ana García" && s.TipoDocumentoNombre == "Aptitud médica");
        lecturasDeTrabajadores.Should().Equal(nameof(ITrabajadoresQueryContext.Trabajadores));
        lecturasDeTipos.Should().Equal(nameof(ITiposDocumentoQueryContext.TiposDocumento));
        lecturasDeEmpresas.Should().Equal(
            [nameof(IEmpresasQueryContext.Empresas)], "solo la que acompaña a la conversación");
    }

    /// <summary>
    /// El detalle dice si el rol obtiene el paquete documental con la misma regla que su descarga; los demás adjuntos del
    /// hilo no cambian.
    /// </summary>
    [Theory]
    [InlineData("Administrador", true)]
    [InlineData("DireccionCae", true)]
    [InlineData("CoordinadorCae", true)]
    [InlineData("GestorCae", true)]
    [InlineData("Consulta", false)]
    [InlineData(null, false)]
    public async Task El_detalle_dice_si_el_rol_puede_descargar_el_paquete_documental(string? rol, bool puede)
    {
        var conversacion = new Conversacion("Solicitud de visita", clienteId: null, empresaId: Guid.NewGuid());
        var recibido = conversacion.AgregarMensaje(
            DireccionMensaje.Entrante, CanalConversacion.Correo, "otro" + RemitentesSinEnvioReal.DominioReservado, "Adjunto");
        var automatico = conversacion.AgregarMensaje(
            DireccionMensaje.Saliente, CanalConversacion.Correo, RemitentesSinEnvioReal.PaqueteAutomatico, "Paquete");
        _comunicaciones.ListaConversaciones.Add(conversacion);
        _comunicaciones.ListaMensajes.AddRange([recibido, automatico]);
        _comunicaciones.ListaAdjuntosMensaje.AddRange(
        [
            new AdjuntoMensaje(recibido.Id, "tc2.pdf", "application/pdf", 1024, "adjuntos/tc2.pdf"),
            new AdjuntoMensaje(automatico.Id, "paquete.zip", "application/zip", 1024, "adjuntos/paquete.zip"),
        ]);

        var detalle = await Detalle(
                new CentrosQueryContextFalso(), new TrabajadoresQueryContextFalso(), new TiposDocumentoQueryContextFalso(),
                new SinVisitas(), new EmpresasQueryContextFalso(), new DocumentosQueryContextFalso(),
                new CurrentUserServiceFalso(_usuario, rol))
            .Handle(new ObtenerConversacionPorIdQuery(conversacion.Id), CancellationToken.None);

        detalle!.Mensajes.SelectMany(m => m.Adjuntos).ToDictionary(a => a.NombreArchivo, a => a.RolPuedeDescargar)
            .Should().BeEquivalentTo(new Dictionary<string, bool> { ["tc2.pdf"] = true, ["paquete.zip"] = puede });
    }

    private ObtenerConversacionPorIdQueryHandler Detalle(
        ICentrosQueryContext centros, ITrabajadoresQueryContext trabajadores, ITiposDocumentoQueryContext tipos,
        IVisitasQueryContext visitas, IEmpresasQueryContext empresas, IDocumentosQueryContext documentos,
        ICurrentUserService? usuario = null) =>
        new(centros, _comunicaciones, trabajadores, tipos, visitas,
            ApplicationServiceCollectionExtensions.CrearLectorDocumentosLegibles(documentos, new ProyectosQueryContextFalso(), _alcance),
            empresas, new ReclamacionesQueryContextFalso(), _alcance, new SanitizadorIdentidad(), motorCoincidencia: null!,
            PoliticaNotaInternaPruebas.Con("GestorCae"), LecturaConVisibilidadPruebas.Sobre(_comunicaciones), usuario);

    /// <summary>Anota cada tabla que se pide al contexto: en la consulta real, cada una es una sentencia.</summary>
    public class Contado<T> : DispatchProxy where T : class
    {
        private readonly List<string> _lecturas = [];
        private T _real = null!;

        public static (T Contexto, IReadOnlyList<string> Lecturas) Sobre(T real)
        {
            var contexto = Create<T, Contado<T>>();
            var contado = (Contado<T>)(object)contexto;
            contado._real = real;
            return (contexto, contado._lecturas);
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            _lecturas.Add(targetMethod!.Name.Replace("get_", string.Empty));
            return targetMethod.Invoke(_real, args);
        }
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

    [Theory]
    [InlineData(TipoEventoConversacion.AdjuntosSinGuardar, "Faltan archivos de un correo recibido: no se han podido guardar aquí.")]
    [InlineData(TipoEventoConversacion.CorreoSinCompletar, "Un correo recibido no se ha terminado de procesar: pueden faltar participantes y propuestas.")]
    public async Task El_detalle_avisa_de_lo_que_le_falta_a_un_correo(TipoEventoConversacion tipo, string esperado)
    {
        // Dos archivos del mismo correo: un aviso guardado por cada uno y una sola línea en el detalle.
        for (var aviso = 0; aviso < (tipo == TipoEventoConversacion.AdjuntosSinGuardar ? 2 : 1); aviso++)
            _comunicaciones.ListaEventosConversacion.Add(new EventoConversacion(
                _conversacion.Id, tipo, _comunicaciones.ListaMensajes.Single().Id, DateTime.UtcNow));

        var detalle = await DetalleAsync(
            new LecturaConVisibilidad(_comunicaciones, new InvalidadorAlcanceInerte(), [], _sesion, _sesion, MemoriasDePrueba.Crear()));

        detalle!.Eventos.Select(e => e.Descripcion).Should().Equal(esperado);
    }

    private Task<ConversacionDetalleDto?> DetalleAsync(LecturaConVisibilidad pieza) =>
        new ObtenerConversacionPorIdQueryHandler(
                new CentrosQueryContextFalso(), _comunicaciones, new TrabajadoresQueryContextFalso(),
                new TiposDocumentoQueryContextFalso(), new SinVisitas(),
                ApplicationServiceCollectionExtensions.CrearLectorDocumentosLegibles(
                    new DocumentosQueryContextFalso(), new ProyectosQueryContextFalso(), _alcance),
                new EmpresasQueryContextFalso(), new ReclamacionesQueryContextFalso(), _alcance, new SanitizadorIdentidad(),
                // Sin Cliente empresarial el detalle no propone vinculación: el motor no se usa.
                motorCoincidencia: null!, PoliticaNotaInternaPruebas.Con("GestorCae"), pieza)
            .Handle(new ObtenerConversacionPorIdQuery(_conversacion.Id), CancellationToken.None);

    /// <summary>Los elementos sembrados que devuelve la consulta; 0 si responde como a quien no tiene acceso.</summary>
    private async Task<int> ElementosLeidosAsync(Consulta consulta)
    {
        var pieza = new LecturaConVisibilidad(_comunicaciones, new InvalidadorAlcanceInerte(), [], _sesion, _sesion, MemoriasDePrueba.Crear());
        var id = _conversacion.Id;
        var gestorCae = new CurrentUserServiceFalso(_usuario, "GestorCae");
        switch (consulta)
        {
            case Consulta.Detalle:
                return (await DetalleAsync(pieza))?.Mensajes.Count ?? 0;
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
        public Task<IReadOnlyList<string>> ObtenerCuerposResueltosAsync(Guid conversacionId, Guid mensajeActualId, CancellationToken cancellationToken) =>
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
