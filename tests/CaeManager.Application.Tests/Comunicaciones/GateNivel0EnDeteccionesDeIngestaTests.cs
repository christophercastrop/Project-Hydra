using CaeManager.Application.Asignaciones;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Deteccion;
using CaeManager.Application.Comunicaciones.Queries.ObtenerSugerenciaVisitaCorreo;
using CaeManager.Application.Cumplimiento;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace CaeManager.Application.Tests.Comunicaciones;

/// <summary>
/// Nivel 0 (DEC-33, REC-035) en las tres detecciones que <c>IngestaWebhookService</c>
/// lanza sobre cada correo entrante. Hasta este incremento eran las únicas consumidoras
/// de un proveedor de IA que no consultaban la instrucción de tratamiento del Tenant
/// propietario: el cuerpo del correo —y, en la detección de gestión, los Trabajadores
/// candidatos con su DNI— salían hacia el proveedor sin comprobar nada.
///
/// Cada detección se prueba por partida doble: sin instrucción vigente no se toca
/// ninguna dependencia (los dobles lanzan si se invocan, así que un gate que no corte
/// revienta el test en vez de pasar en silencio), y con instrucción vigente la misma
/// llamada sí sigue su curso. Sin ese segundo test, un servicio que no hiciera nada
/// nunca daría rojo.
/// </summary>
public class GateNivel0EnDeteccionesDeIngestaTests
{
    private static readonly Guid TenantId = Guid.NewGuid();

    /// <summary>
    /// El Cliente CAE del correo — <c>Centro.ClienteId</c>, rol de la Empresa contraparte
    /// dentro de este Tenant; no el Cliente comercial TALVEG. Los dobles de los tests «sin
    /// instrucción vigente» traen datos que casan con él a propósito: con las colecciones
    /// vacías, el servicio se paraba por su propia regla («sin Centros no hay nada que
    /// sugerir») antes de llegar al proveedor, de modo que al quitar el gate el rojo lo
    /// producía el contador de consultas y no la llamada al proveedor. El test decía
    /// observar una cosa y observaba otra.
    /// </summary>
    private static readonly Guid ClienteId = Guid.NewGuid();

    // ─────────────────────────── Relevancia CAE ───────────────────────────

    [Fact]
    public async Task Sin_instruccion_vigente_la_relevancia_cae_no_llega_al_proveedor()
    {
        var clasificaciones = new ClasificacionRelevanciaCaeRepositorioEspia();
        var registro = new LoggerRecolector<RelevanciaCaeService>();
        var servicio = new RelevanciaCaeService(
            new DeteccionRelevanciaQueLanzaSiSeInvoca(), clasificaciones,
            new InstruccionTratamientoIaFalsa(habilitada: false), new TenantActualFalso(TenantId), registro);

        await servicio.ProcesarAsync(ConversacionConUnMensaje(), CancellationToken.None);

        clasificaciones.Consultas.Should().Be(0, "el gate va por delante de tocar nada");
        registro.Mensajes.Should().ContainSingle().Which.Should().Contain("Nivel 0");
    }

    [Fact]
    public async Task Con_instruccion_vigente_la_relevancia_cae_sigue_su_curso()
    {
        var clasificaciones = new ClasificacionRelevanciaCaeRepositorioEspia();
        var deteccion = new DeteccionRelevanciaEspia();
        var servicio = new RelevanciaCaeService(
            deteccion, clasificaciones,
            new InstruccionTratamientoIaFalsa(habilitada: true), new TenantActualFalso(TenantId),
            new LoggerRecolector<RelevanciaCaeService>());

        await servicio.ProcesarAsync(ConversacionConUnMensaje(), CancellationToken.None);

        clasificaciones.Consultas.Should().Be(1);
        deteccion.Llamadas.Should().Be(1);
    }

    [Fact]
    public async Task Sin_tenant_resuelto_la_relevancia_cae_falla_cerrada()
    {
        var clasificaciones = new ClasificacionRelevanciaCaeRepositorioEspia();
        var servicio = new RelevanciaCaeService(
            new DeteccionRelevanciaQueLanzaSiSeInvoca(), clasificaciones,
            new InstruccionTratamientoIaQueLanzaSiSeInvoca(), new TenantActualFalso(null),
            new LoggerRecolector<RelevanciaCaeService>());

        await servicio.ProcesarAsync(ConversacionConUnMensaje(), CancellationToken.None);

        clasificaciones.Consultas.Should().Be(0);
    }

    // ─────────────────────────── Sugerencia de visita ───────────────────────────

    [Fact]
    public async Task Sin_instruccion_vigente_la_sugerencia_de_visita_no_llega_al_proveedor()
    {
        // Con un Centro del Cliente, quitar el gate lleva el flujo hasta
        // DeteccionVisitaQueLanzaSiSeInvoca: el rojo de la mutación lo produce la
        // llamada al proveedor, que es lo que este test dice observar.
        var centros = new CentrosQueryContextEspia(CentroDelCliente());
        var registro = new LoggerRecolector<SugerenciaVisitaCorreoService>();
        var servicio = new SugerenciaVisitaCorreoService(
            centros, new DeteccionVisitaQueLanzaSiSeInvoca(), new SugerenciaVisitaRepositorioQueLanzaSiSeInvoca(),
            new InstruccionTratamientoIaFalsa(habilitada: false), new TenantActualFalso(TenantId), registro);

        await servicio.ProcesarAsync(MensajeEntrante(), ClienteId, CancellationToken.None);

        centros.Consultas.Should().Be(0, "el gate va por delante de cargar los Centros candidatos");
        registro.Mensajes.Should().ContainSingle().Which.Should().Contain("Nivel 0");
    }

    [Fact]
    public async Task Con_instruccion_vigente_la_sugerencia_de_visita_sigue_su_curso()
    {
        var centros = new CentrosQueryContextEspia();
        var servicio = new SugerenciaVisitaCorreoService(
            centros, new DeteccionVisitaQueLanzaSiSeInvoca(), new SugerenciaVisitaRepositorioQueLanzaSiSeInvoca(),
            new InstruccionTratamientoIaFalsa(habilitada: true), new TenantActualFalso(TenantId),
            new LoggerRecolector<SugerenciaVisitaCorreoService>());

        await servicio.ProcesarAsync(MensajeEntrante(), Guid.NewGuid(), CancellationToken.None);

        // Sin Centros el servicio se para ahí por su propia regla (v1 no sugiere crear
        // el Centro): lo que demuestra el paso del gate es que llegó a consultarlos.
        centros.Consultas.Should().Be(1);
    }

    [Fact]
    public async Task Cada_Centro_candidato_llega_con_sus_otros_nombres_y_sus_no_confundir_sin_cruzarse()
    {
        var centro = CentroDelCliente();
        var centros = new CentrosQueryContextEspia(centro);
        CentroAlias Nombre(Guid centroId, string texto, ClaseAliasCentro clase) =>
            new(centroId, texto, clase, OrigenAliasCentro.Correo, Guid.NewGuid(), DateTime.UtcNow);
        centros.Alias.AddRange([
            Nombre(centro.Id, "Río Claro", ClaseAliasCentro.OtroNombre), Nombre(centro.Id, "Monte Alto", ClaseAliasCentro.NoConfundir),
            Nombre(Guid.NewGuid(), "De otro Centro", ClaseAliasCentro.OtroNombre)]);
        var deteccion = new DeteccionVisitaCapturadora();
        var servicio = new SugerenciaVisitaCorreoService(
            centros, deteccion, new SugerenciaVisitaRepositorioQueLanzaSiSeInvoca(),
            new InstruccionTratamientoIaFalsa(habilitada: true), new TenantActualFalso(TenantId),
            new LoggerRecolector<SugerenciaVisitaCorreoService>());

        await servicio.ProcesarAsync(MensajeEntrante(), ClienteId, CancellationToken.None);

        var candidato = deteccion.Candidatos.Should().ContainSingle().Subject;
        candidato.OtrosNombres.Should().Equal("Río Claro");
        candidato.NoConfundirCon.Should().Equal("Monte Alto");
    }

    /// <summary>
    /// La sugerencia sin Centro la lee quien ve el hilo, y el hilo puede pasar a otro Cliente empresarial. El
    /// detector devuelve aquí un resumen de la IA que sí habla del Centro: no puede llegar a quien recibe el hilo, se
    /// escriba como se escriba el nombre.
    /// </summary>
    [Theory]
    [InlineData("Visita a Río Claro")]
    [InlineData("Visita a Ríos Claros")]
    [InlineData("Visita a Río, sector Claro")]
    [InlineData("Visita al Centro del Cliente")]
    public async Task Al_reasignar_el_hilo_la_sugerencia_sin_Centro_no_dice_nada_de_lo_que_escribio_la_IA(string resumenIa)
    {
        var conversacion = new Conversacion("Acceso", ClienteId);
        conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "obra@ejemplo.test", "<p>Entramos el lunes.</p>");
        var repositorio = new SugerenciaVisitaCorreoRepositorioFalso();
        var servicio = new SugerenciaVisitaCorreoService(
            new CentrosQueryContextEspia(CentroDelCliente()), new DeteccionVisitaFija(resumenIa), repositorio,
            new InstruccionTratamientoIaFalsa(habilitada: true), new TenantActualFalso(TenantId),
            new LoggerRecolector<SugerenciaVisitaCorreoService>());
        await servicio.ProcesarAsync(conversacion.Mensajes.Single(), ClienteId, CancellationToken.None);
        var sugerencia = repositorio.Sugerencias.Should().ContainSingle().Subject;

        var otroCliente = Guid.NewGuid();
        conversacion.AsignarCliente(otroCliente);
        var comunicaciones = new ComunicacionesQueryContextFalso();
        comunicaciones.ListaConversaciones.Add(conversacion);
        comunicaciones.ListaMensajes.AddRange(conversacion.Mensajes);
        comunicaciones.ListaSugerenciasVisitaCorreo.Add(sugerencia);

        var leida = await new ObtenerSugerenciaVisitaCorreoQueryHandler(
                comunicaciones, new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [otroCliente]))
            .Handle(new ObtenerSugerenciaVisitaCorreoQuery(sugerencia.Id), CancellationToken.None);

        leida.Should().NotBeNull("sin Centro no hay cartera que la oculte: por eso importa lo que dice");
        leida!.CentroId.Should().BeNull();
        leida.Resumen.Should().Be("El correo parece solicitar una visita el 26/10/2026. Falta elegir el Centro.");
        leida.FechaInicio.Should().Be(new DateOnly(2026, 10, 26), "las fechas se siguen proponiendo");
    }

    /// <summary>Un resumen en blanco de la IA es como si no hubiera resumen: la sugerencia se guarda y el correo no falla.</summary>
    [Theory]
    [InlineData(false, "El correo parece solicitar una visita el 26/10/2026. Falta elegir el Centro.")]
    [InlineData(true, "El correo parece solicitar una visita.")]
    public async Task Un_resumen_en_blanco_no_hace_fallar_la_lectura_del_correo(bool conCentro, string esperado)
    {
        var centro = CentroDelCliente();
        var conversacion = new Conversacion("Acceso", ClienteId);
        conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "obra@ejemplo.test", "<p>Entramos el lunes.</p>");
        var repositorio = new SugerenciaVisitaCorreoRepositorioFalso();
        var servicio = new SugerenciaVisitaCorreoService(
            new CentrosQueryContextEspia(centro), new DeteccionVisitaFija(" ", conCentro ? centro.Id : null), repositorio,
            new InstruccionTratamientoIaFalsa(habilitada: true), new TenantActualFalso(TenantId),
            new LoggerRecolector<SugerenciaVisitaCorreoService>());

        await servicio.ProcesarAsync(conversacion.Mensajes.Single(), ClienteId, CancellationToken.None);

        repositorio.Sugerencias.Should().ContainSingle().Which.Resumen.Should().Be(esperado);
    }

    /// <summary>Un correo que se termina de procesar en otro intento conserva la sugerencia que ya tenía, sin repetir la consulta a la IA.</summary>
    [Fact]
    public async Task Repetir_un_correo_no_duplica_su_sugerencia_de_visita()
    {
        var mensaje = MensajeEntrante();
        var repositorio = new SugerenciaVisitaCorreoRepositorioFalso();
        SugerenciaVisitaCorreoService Con(IDeteccionVisitaCorreoService deteccion) => new(
            new CentrosQueryContextEspia(CentroDelCliente()), deteccion, repositorio,
            new InstruccionTratamientoIaFalsa(habilitada: true), new TenantActualFalso(TenantId),
            new LoggerRecolector<SugerenciaVisitaCorreoService>());
        await Con(new DeteccionVisitaFija("Visita")).ProcesarAsync(mensaje, ClienteId, CancellationToken.None);

        await Con(new DeteccionVisitaQueLanzaSiSeInvoca()).ProcesarAsync(mensaje, ClienteId, CancellationToken.None);

        repositorio.Sugerencias.Should().ContainSingle();
    }

    [Fact]
    public async Task Repetir_un_correo_devuelve_la_sugerencia_de_gestion_que_ya_tenia()
    {
        var centro = CentroDelCliente();
        var trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Ana", "Pérez", "12345678Z");
        var mensaje = MensajeEntrante();
        var guardada = new SugerenciaGestionCorreo(mensaje.Id, "Renovar un documento", 80);
        // La detección lanza si se invoca.
        var servicio = ServicioDeGestion(new CentrosQueryContextEspia(centro), true, new LoggerRecolector<SugerenciaGestionCorreoService>(),
            new AsignacionesDePrueba(new Asignacion(trabajador.Id, centro.Id, DiaDeNegocio.Hoy())), new TrabajadoresDePrueba(trabajador),
            new TiposDocumentoQueryContextConUno(), guardada: guardada);

        (await servicio.ProcesarAsync(mensaje, ClienteId)).Sugerencia.Should().BeSameAs(guardada);
    }

    /// <summary>Lo que devuelve el detector, sin pasar por la IA.</summary>
    private sealed class DeteccionVisitaFija(string resumenIa, Guid? centroId = null) : IDeteccionVisitaCorreoService
    {
        public Task<Result<DeteccionVisitaCorreoDto>> DetectarAsync(
            string cuerpoMensaje, IReadOnlyList<CentroCandidatoVisitaDto> centrosDisponibles, DateOnly fechaReferencia,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Exito(new DeteccionVisitaCorreoDto(true, centroId, new DateOnly(2026, 10, 26), null, resumenIa, 80, 0, 70)));
    }

    private sealed class DeteccionVisitaCapturadora : IDeteccionVisitaCorreoService
    {
        public IReadOnlyList<CentroCandidatoVisitaDto> Candidatos { get; private set; } = [];

        public Task<Result<DeteccionVisitaCorreoDto>> DetectarAsync(
            string cuerpoMensaje, IReadOnlyList<CentroCandidatoVisitaDto> centrosDisponibles, DateOnly fechaReferencia,
            CancellationToken cancellationToken = default)
        {
            Candidatos = centrosDisponibles;
            return Task.FromResult(Result.Exito(new DeteccionVisitaCorreoDto(false, null, null, null, null, 0, 0, 0)));
        }
    }

    // ─────────────────────────── Sugerencia de gestión ───────────────────────────

    [Fact]
    public async Task Sin_instruccion_vigente_la_sugerencia_de_gestion_no_llega_al_proveedor()
    {
        // Centro + Asignación + TipoDocumento de ámbito Trabajador: lo justo para que,
        // sin gate, el flujo recorra las cuatro consultas y llame al proveedor con los
        // Trabajadores candidatos. Es la salida de datos personales que este gate corta,
        // así que es la que el test tiene que poder observar.
        var centro = CentroDelCliente();
        var centros = new CentrosQueryContextEspia(centro);
        var registro = new LoggerRecolector<SugerenciaGestionCorreoService>();
        var servicio = ServicioDeGestion(
            centros, habilitada: false, registro,
            new AsignacionesQueryContextConUna(centro.Id),
            new TrabajadoresQueryContextVacio(),
            new TiposDocumentoQueryContextConUno());

        var resultado = await servicio.ProcesarAsync(MensajeEntrante(), ClienteId, CancellationToken.None);

        centros.Consultas.Should().Be(0, "el gate va por delante de cargar Centros, Asignaciones y Trabajadores");
        resultado.Should().Be(ResultadoDeteccionGestionDto.Vacio);
        registro.Mensajes.Should().ContainSingle().Which.Should().Contain("Nivel 0");
    }

    [Fact]
    public async Task Con_instruccion_vigente_la_sugerencia_de_gestion_sigue_su_curso()
    {
        var centros = new CentrosQueryContextEspia();
        var servicio = ServicioDeGestion(centros, habilitada: true, new LoggerRecolector<SugerenciaGestionCorreoService>());

        await servicio.ProcesarAsync(MensajeEntrante(), Guid.NewGuid(), CancellationToken.None);

        centros.Consultas.Should().Be(1);
    }

    [Fact]
    public async Task Solo_los_Trabajadores_con_Asignacion_activa_llegan_a_la_deteccion()
    {
        var centro = CentroDelCliente();
        var activo = Trabajador.DeEmpresa(Guid.NewGuid(), "Ana", "Pérez", "12345678Z");
        var historico = Trabajador.DeEmpresa(Guid.NewGuid(), "Luis", "Mora", "X1234567L");
        var alta = new Asignacion(activo.Id, centro.Id, DiaDeNegocio.Hoy());
        var baja = new Asignacion(historico.Id, centro.Id, DiaDeNegocio.Hoy());
        baja.DarDeBaja(DiaDeNegocio.Hoy());
        var anterior = new Asignacion(activo.Id, centro.Id, DiaDeNegocio.Hoy());
        anterior.DarDeBaja(DiaDeNegocio.Hoy());
        var otroCentro = new Asignacion(historico.Id, Guid.NewGuid(), DiaDeNegocio.Hoy());
        var deteccion = new DeteccionGestionCapturadora();
        var servicio = ServicioDeGestion(new CentrosQueryContextEspia(centro), true,
            new LoggerRecolector<SugerenciaGestionCorreoService>(),
            new AsignacionesDePrueba(alta, baja, anterior, otroCentro),
            new TrabajadoresDePrueba(activo, historico), new TiposDocumentoQueryContextConUno(), deteccion);

        await servicio.ProcesarAsync(MensajeEntrante(), ClienteId);

        deteccion.Candidatos.Should().ContainSingle().Which.Id.Should().Be(activo.Id);
        deteccion.Candidatos.Should().NotContain(t => t.Id == historico.Id);
    }

    [Fact]
    public async Task Sin_ninguna_Asignacion_activa_no_se_carga_ningun_Trabajador_ni_se_llama_a_la_deteccion()
    {
        var centro = CentroDelCliente();
        var historico = Trabajador.DeEmpresa(Guid.NewGuid(), "Luis", "Mora", "X1234567L");
        var baja = new Asignacion(historico.Id, centro.Id, DiaDeNegocio.Hoy());
        baja.DarDeBaja(DiaDeNegocio.Hoy());
        // Trabajadores, tipos de documento y detección lanzan si se invocan.
        var servicio = ServicioDeGestion(new CentrosQueryContextEspia(centro), true,
            new LoggerRecolector<SugerenciaGestionCorreoService>(), new AsignacionesDePrueba(baja));

        var resultado = await servicio.ProcesarAsync(MensajeEntrante(), ClienteId);

        resultado.Should().Be(ResultadoDeteccionGestionDto.Vacio);
    }

    private sealed class AsignacionesDePrueba(params Asignacion[] asignaciones) : IAsignacionesQueryContext
    {
        public IQueryable<Asignacion> Asignaciones => new TestAsyncQueryable<Asignacion>(asignaciones.AsQueryable());
    }

    private sealed class TrabajadoresDePrueba(params Trabajador[] trabajadores) : ITrabajadoresQueryContext
    {
        public IQueryable<Trabajador> Trabajadores => new TestAsyncQueryable<Trabajador>(trabajadores.AsQueryable());
        public IQueryable<DeteccionTrabajador> DeteccionesTrabajador => throw new NotSupportedException();
    }

    private sealed class DeteccionGestionCapturadora : IDeteccionGestionCorreoService
    {
        public IReadOnlyList<TrabajadorCandidatoGestionDto> Candidatos { get; private set; } = [];

        public Task<Result<DeteccionGestionCorreoDto>> DetectarAsync(string cuerpoMensaje,
            IReadOnlyList<TrabajadorCandidatoGestionDto> trabajadoresDisponibles,
            IReadOnlyList<TipoDocumentoCandidatoGestionDto> tiposDocumentoDisponibles,
            CancellationToken cancellationToken = default)
        {
            Candidatos = trabajadoresDisponibles;
            return Task.FromResult(Result.Exito(new DeteccionGestionCorreoDto(false, "No aplica", 100, [])));
        }
    }

    private static SugerenciaGestionCorreoService ServicioDeGestion(
        ICentrosQueryContext centros, bool habilitada, ILogger<SugerenciaGestionCorreoService> registro,
        IAsignacionesQueryContext? asignaciones = null,
        ITrabajadoresQueryContext? trabajadores = null,
        ITiposDocumentoQueryContext? tiposDocumento = null,
        IDeteccionGestionCorreoService? deteccion = null,
        bool? vigente = null,
        SugerenciaGestionCorreo? guardada = null) =>
        new(centros,
            asignaciones ?? new AsignacionesQueryContextQueLanzaSiSeInvoca(),
            trabajadores ?? new TrabajadoresQueryContextQueLanzaSiSeInvoca(),
            tiposDocumento ?? new TiposDocumentoQueryContextQueLanzaSiSeInvoca(),
            deteccion ?? new DeteccionGestionQueLanzaSiSeInvoca(),
            new SugerenciaGestionRepositorioQueLanzaSiSeInvoca(guardada),
            new InstruccionTratamientoIaFalsa(habilitada, vigente),
            new TenantActualFalso(TenantId),
            registro);

    // ─────────────────────────── Causa en el registro (#2010, D-7) ───────────────────────────
    // Revisión Codex P3 de la PR #2274: con la IA excluida por objeción a un subencargado, el registro no puede decir
    // «sin instrucción vigente», porque la hay. Cada servicio, con cada causa.

    [Theory]
    [InlineData(false, MotivoIaNoHabilitada.SinInstruccion)]
    [InlineData(true, MotivoIaNoHabilitada.DesactivadaPorObjecion)]
    public async Task La_relevancia_cae_registra_la_causa_real(bool vigente, string motivo)
    {
        var registro = new LoggerRecolector<RelevanciaCaeService>();
        var servicio = new RelevanciaCaeService(
            new DeteccionRelevanciaQueLanzaSiSeInvoca(), new ClasificacionRelevanciaCaeRepositorioEspia(),
            new InstruccionTratamientoIaFalsa(habilitada: false, vigente), new TenantActualFalso(TenantId), registro);

        await servicio.ProcesarAsync(ConversacionConUnMensaje(), CancellationToken.None);

        registro.Mensajes.Should().ContainSingle().Which.Should().Contain(motivo);
    }

    [Theory]
    [InlineData(false, MotivoIaNoHabilitada.SinInstruccion)]
    [InlineData(true, MotivoIaNoHabilitada.DesactivadaPorObjecion)]
    public async Task La_sugerencia_de_visita_registra_la_causa_real(bool vigente, string motivo)
    {
        var registro = new LoggerRecolector<SugerenciaVisitaCorreoService>();
        var servicio = new SugerenciaVisitaCorreoService(
            new CentrosQueryContextEspia(CentroDelCliente()), new DeteccionVisitaQueLanzaSiSeInvoca(),
            new SugerenciaVisitaRepositorioQueLanzaSiSeInvoca(),
            new InstruccionTratamientoIaFalsa(habilitada: false, vigente), new TenantActualFalso(TenantId), registro);

        await servicio.ProcesarAsync(MensajeEntrante(), ClienteId, CancellationToken.None);

        registro.Mensajes.Should().ContainSingle().Which.Should().Contain(motivo);
    }

    [Theory]
    [InlineData(false, MotivoIaNoHabilitada.SinInstruccion)]
    [InlineData(true, MotivoIaNoHabilitada.DesactivadaPorObjecion)]
    public async Task La_sugerencia_de_gestion_registra_la_causa_real(bool vigente, string motivo)
    {
        var registro = new LoggerRecolector<SugerenciaGestionCorreoService>();
        var servicio = ServicioDeGestion(new CentrosQueryContextEspia(CentroDelCliente()), habilitada: false, registro, vigente: vigente);

        await servicio.ProcesarAsync(MensajeEntrante(), ClienteId, CancellationToken.None);

        registro.Mensajes.Should().ContainSingle().Which.Should().Contain(motivo);
    }

    [Fact]
    public async Task Sin_tenant_resuelto_el_registro_no_atribuye_la_omision_a_la_instruccion()
    {
        var registro = new LoggerRecolector<RelevanciaCaeService>();
        var servicio = new RelevanciaCaeService(
            new DeteccionRelevanciaQueLanzaSiSeInvoca(), new ClasificacionRelevanciaCaeRepositorioEspia(),
            new InstruccionTratamientoIaQueLanzaSiSeInvoca(), new TenantActualFalso(null), registro);

        await servicio.ProcesarAsync(ConversacionConUnMensaje(), CancellationToken.None);

        registro.Mensajes.Should().ContainSingle().Which.Should().Contain(MotivoIaNoHabilitada.SinTenant);
    }

    // ─────────────────────────── Material de prueba ───────────────────────────

    private static Conversacion ConversacionConUnMensaje()
    {
        var conversacion = new Conversacion("Documentación pendiente", Guid.NewGuid());
        conversacion.AgregarMensaje(
            DireccionMensaje.Entrante, CanalConversacion.Correo, "obra@ejemplo.test", "<p>Nos falta el reconocimiento médico.</p>");
        return conversacion;
    }

    private static Mensaje MensajeEntrante() => ConversacionConUnMensaje().Mensajes.Single();

    /// <summary><paramref name="vigente"/> sin <paramref name="habilitada"/> es la IA excluida por objeción a un subencargado.</summary>
    private sealed class InstruccionTratamientoIaFalsa(bool habilitada, bool? vigente = null) : IInstruccionTratamientoIaService
    {
        public Task<bool> EstaHabilitadaAsync(Guid tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult(habilitada);

        public Task<bool> TieneInstruccionVigenteAsync(Guid tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult(vigente ?? habilitada);
    }

    /// <summary>Sin tenant resuelto no debe llegarse siquiera a preguntar por la instrucción.</summary>
    private sealed class InstruccionTratamientoIaQueLanzaSiSeInvoca : IInstruccionTratamientoIaService
    {
        public Task<bool> EstaHabilitadaAsync(Guid tenantId, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Sin tenant resuelto no se consulta la instrucción de tratamiento.");
    }

    private sealed class TenantActualFalso(Guid? tenantId) : ITenantActual
    {
        public Guid? TenantId => tenantId;
    }

    private sealed class LoggerRecolector<T> : ILogger<T>
    {
        public List<string> Mensajes { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Mensajes.Add(formatter(state, exception));
    }

    private sealed class ClasificacionRelevanciaCaeRepositorioEspia : IClasificacionRelevanciaCaeRepository
    {
        public int Consultas { get; private set; }

        public void Agregar(ClasificacionRelevanciaCae clasificacion) { }

        public Task<ClasificacionRelevanciaCae?> ObtenerPorConversacionIdAsync(Guid conversacionId, CancellationToken cancellationToken = default)
        {
            Consultas++;
            return Task.FromResult<ClasificacionRelevanciaCae?>(null);
        }
    }

    private sealed class DeteccionRelevanciaQueLanzaSiSeInvoca : IDeteccionRelevanciaCaeService
    {
        public Task<Result<DeteccionRelevanciaCaeDto>> DetectarAsync(
            IReadOnlyList<MensajeParaRelevanciaCae> mensajes, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Sin instrucción de tratamiento vigente no puede salir nada hacia el proveedor de IA.");
    }

    private sealed class DeteccionRelevanciaEspia : IDeteccionRelevanciaCaeService
    {
        public int Llamadas { get; private set; }

        public Task<Result<DeteccionRelevanciaCaeDto>> DetectarAsync(
            IReadOnlyList<MensajeParaRelevanciaCae> mensajes, CancellationToken cancellationToken = default)
        {
            Llamadas++;
            return Task.FromResult(Result.Exito(new DeteccionRelevanciaCaeDto(false, "Solo negociación comercial.", 80)));
        }
    }

    private sealed class DeteccionVisitaQueLanzaSiSeInvoca : IDeteccionVisitaCorreoService
    {
        public Task<Result<DeteccionVisitaCorreoDto>> DetectarAsync(
            string cuerpoMensaje, IReadOnlyList<CentroCandidatoVisitaDto> centrosDisponibles, DateOnly fechaReferencia,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Sin instrucción de tratamiento vigente no puede salir nada hacia el proveedor de IA.");
    }

    private sealed class DeteccionGestionQueLanzaSiSeInvoca : IDeteccionGestionCorreoService
    {
        public Task<Result<DeteccionGestionCorreoDto>> DetectarAsync(
            string cuerpoMensaje, IReadOnlyList<TrabajadorCandidatoGestionDto> trabajadoresDisponibles,
            IReadOnlyList<TipoDocumentoCandidatoGestionDto> tiposDocumentoDisponibles, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Sin instrucción de tratamiento vigente no puede salir nada hacia el proveedor de IA.");
    }

    private sealed class SugerenciaVisitaRepositorioQueLanzaSiSeInvoca : ISugerenciaVisitaCorreoRepository
    {
        public Task<SugerenciaVisitaCorreo?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("No hay sugerencia que leer en este flujo.");

        public Task<bool> ExisteDelMensajeAsync(Guid mensajeId, CancellationToken cancellationToken = default) => Task.FromResult(false);

        public void Agregar(SugerenciaVisitaCorreo sugerencia) =>
            throw new InvalidOperationException("Sin detección no puede crearse ninguna sugerencia.");
    }

    private sealed class SugerenciaGestionRepositorioQueLanzaSiSeInvoca(SugerenciaGestionCorreo? guardada = null) : ISugerenciaGestionCorreoRepository
    {
        public Task<SugerenciaGestionCorreo?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("No hay sugerencia que leer en este flujo.");

        public Task<SugerenciaGestionCorreo?> ObtenerDelMensajeAsync(Guid mensajeId, CancellationToken cancellationToken = default) =>
            Task.FromResult(guardada?.MensajeId == mensajeId ? guardada : null);

        public void Agregar(SugerenciaGestionCorreo sugerencia) =>
            throw new InvalidOperationException("Sin detección no puede crearse ninguna sugerencia.");
    }

    /// <summary>
    /// Cuenta accesos y devuelve los Centros que se le pasen al construirla — vacía por
    /// defecto en los tests que no necesitan pasar del gate, con un Centro real en los
    /// que sí (ver <see cref="CentroDelCliente"/>).
    /// </summary>
    private sealed class CentrosQueryContextEspia(params Centro[] centros) : ICentrosQueryContext
    {
        public int Consultas { get; private set; }

        public IQueryable<Centro> Centros
        {
            get
            {
                Consultas++;
                return new TestAsyncQueryable<Centro>(centros.AsQueryable());
            }
        }

        public List<CentroAlias> Alias { get; } = [];

        public IQueryable<CentroAlias> CentrosAlias => new TestAsyncQueryable<CentroAlias>(Alias.AsQueryable());

        public IQueryable<CanalGestionDocumental> CanalesGestionDocumental =>
            new TestAsyncQueryable<CanalGestionDocumental>(new List<CanalGestionDocumental>().AsQueryable());
    }

    private static Centro CentroDelCliente() => new(ClienteId, Guid.NewGuid(), "Centro del Cliente");

    /// <summary>Una asignación activa en ese Centro: sin ella el flujo de gestión se para antes del proveedor.</summary>
    private sealed class AsignacionesQueryContextConUna(Guid centroId) : IAsignacionesQueryContext
    {
        public IQueryable<Asignacion> Asignaciones =>
            new TestAsyncQueryable<Asignacion>(
                new List<Asignacion> { new(Guid.NewGuid(), centroId, DiaDeNegocio.Hoy()) }.AsQueryable());
    }

    /// <summary>
    /// Sin Trabajadores: el servicio no corta por lista vacía, así que la llamada al
    /// proveedor se produce igual y el test no necesita fabricar un Trabajador.
    /// </summary>
    private sealed class TrabajadoresQueryContextVacio : ITrabajadoresQueryContext
    {
        public IQueryable<Trabajador> Trabajadores =>
            new TestAsyncQueryable<Trabajador>(new List<Trabajador>().AsQueryable());

        public IQueryable<DeteccionTrabajador> DeteccionesTrabajador =>
            throw new InvalidOperationException("Este flujo no lee detecciones de trabajador.");
    }

    private sealed class TiposDocumentoQueryContextConUno : ITiposDocumentoQueryContext
    {
        public IQueryable<TipoDocumento> TiposDocumento =>
            new TestAsyncQueryable<TipoDocumento>(
                new List<TipoDocumento>
                {
                    new("Reconocimiento médico", vigenciaMeses: 12, aplicaVencimientoAutomatico: true, orden: 1, AmbitoAplicacion.Trabajador),
                }.AsQueryable());

        public IQueryable<TipoDocumentoCentro> TiposDocumentoCentros => throw new InvalidOperationException("No se usa en este flujo.");

        public IQueryable<TipoDocumentoAlias> TiposDocumentoAlias => throw new InvalidOperationException("No se usa en este flujo.");

        public IQueryable<ConfiguracionIaDocumentoCliente> ConfiguracionesIaDocumentoCliente =>
            throw new InvalidOperationException("Este flujo no mira los niveles 1 y 2.");

        public IQueryable<ToleranciaDocumentoClienteEmpresarial> ToleranciasDocumentoClienteEmpresarial =>
            throw new InvalidOperationException("Este flujo no mira la tolerancia.");
    }

    private sealed class AsignacionesQueryContextQueLanzaSiSeInvoca : IAsignacionesQueryContext
    {
        public IQueryable<Asignacion> Asignaciones =>
            throw new InvalidOperationException("Sin Centros no se cargan Asignaciones.");
    }

    private sealed class TrabajadoresQueryContextQueLanzaSiSeInvoca : ITrabajadoresQueryContext
    {
        public IQueryable<Trabajador> Trabajadores =>
            throw new InvalidOperationException("Sin Asignaciones no se cargan Trabajadores.");

        public IQueryable<DeteccionTrabajador> DeteccionesTrabajador =>
            throw new InvalidOperationException("Este flujo no lee detecciones de trabajador.");
    }

    private sealed class TiposDocumentoQueryContextQueLanzaSiSeInvoca : ITiposDocumentoQueryContext
    {
        public IQueryable<TipoDocumento> TiposDocumento =>
            throw new InvalidOperationException("Sin Trabajadores candidatos no se cargan TiposDocumento.");

        public IQueryable<TipoDocumentoCentro> TiposDocumentoCentros => throw new InvalidOperationException("No se usa en este flujo.");

        public IQueryable<TipoDocumentoAlias> TiposDocumentoAlias => throw new InvalidOperationException("No se usa en este flujo.");

        public IQueryable<ConfiguracionIaDocumentoCliente> ConfiguracionesIaDocumentoCliente => throw new InvalidOperationException("No se usa en este flujo.");

        public IQueryable<ToleranciaDocumentoClienteEmpresarial> ToleranciasDocumentoClienteEmpresarial => throw new InvalidOperationException("No se usa en este flujo.");
    }
}
