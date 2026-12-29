using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Comunicaciones.LecturaVega;
using CaeManager.Application.Cumplimiento;
using CaeManager.Application.DocumentosIa;
using CaeManager.Application.DocumentosIa.Common;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CaeManager.Application.Tests.Comunicaciones;

/// <summary>
/// Lectura en segundo plano de los adjuntos de entrada (DN-K, PR 1): las tres puertas antes de la IA (interruptor propio
/// <c>LecturaVegaAdjunto:Activa</c>, <c>ExtraccionDocumentoAdjunto:Activa</c> compartida con F-05 y Nivel 0), lo que se guarda,
/// la idempotencia y que un fallo de Vega no se propague. El Tenant de la fila lo sella el interceptor desde el Tenant
/// ambiente y lo fija RLS: aquí se prueba que el paso decide con ese Tenant; la fila bajo RLS la prueba
/// <c>LecturaVegaAdjuntoBajoRlsTests</c> (integración, solo CI).
/// </summary>
public class LecturaVegaAdjuntosEntrantesServiceTests
{
    private static readonly byte[] CabeceraPdf = "%PDF-1.7\n"u8.ToArray();

    private readonly Guid _tenant = Guid.NewGuid();
    private readonly ComunicacionesQueryContextFalso _comunicaciones = new();
    private readonly TiposDocumentoQueryContextFalso _tipos = new();
    private readonly TrabajadoresQueryContextFalso _trabajadores = new();
    private FileStorageServiceFalso _almacen = new();
    private readonly Instruccion _instruccion = new();
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly RouterContado _router = new();
    private readonly Repositorio _repositorio;
    private readonly RelojFijo _reloj;
    private readonly AvisosTopeLecturaVegaAdjunto _avisos = new();
    private readonly LoggerCaptura _logger = new();
    private readonly DateTime _ahora = DateTime.UtcNow;
    private bool _activa = true;
    private bool _lecturaActiva = true;
    private int? _tope = 100;
    private long _presupuestoBytes = 1L << 34;

    public LecturaVegaAdjuntosEntrantesServiceTests()
    {
        _repositorio = new Repositorio(_comunicaciones);
        _reloj = new RelojFijo(_ahora);
    }

    private LecturaVegaAdjuntosEntrantesService Crear(
        PresupuestoMemoriaDocumentos? presupuesto = null, ILogger<LecturaVegaAdjuntosEntrantesService>? registro = null)
    {
        var opciones = Options.Create(new ExtraccionDocumentoAdjuntoOptions { Activa = _activa });
        var opcionesLectura = Options.Create(new LecturaVegaAdjuntoOptions { Activa = _lecturaActiva, TopeDiarioPorTenant = _tope });
        var tenant = new Tenant(_tenant);
        presupuesto ??= new PresupuestoMemoriaDocumentos(
            Options.Create(new OpcionesPresupuestoMemoriaDocumentos { MaximoBytes = _presupuestoBytes, EsperaMaxima = TimeSpan.FromMilliseconds(100) }),
            TimeProvider.System);
        var lector = new LectorVegaAdjunto(
            _almacen, presupuesto, _router, opciones, _instruccion, tenant, _tipos, _trabajadores, _empresas);
        return new LecturaVegaAdjuntosEntrantesService(
            _comunicaciones, lector, _repositorio, opcionesLectura, opciones, _instruccion, tenant, _reloj, _avisos, registro ?? _logger);
    }

    /// <summary>Una lectura ya guardada de otro adjunto, con la hora de lectura dada (cuenta para el tope de ese día).</summary>
    private void LecturaYaGuardada(DateTime leidaEnUtc, bool fallida = false) =>
        _comunicaciones.ListaLecturasVegaAdjunto.Add(fallida
            ? LecturaVegaAdjunto.Fallida(Guid.NewGuid(), "DocumentAI.SinProveedor", leidaEnUtc)
            : LecturaVegaAdjunto.Leida(Guid.NewGuid(), true, null, null, 80, null, null, null, leidaEnUtc));

    /// <summary>
    /// Por defecto, un adjunto de entrada ingerido ahora. <paramref name="sinIngesta"/> deja la hora de ingesta sin fijar,
    /// como en un adjunto anterior a la columna; <paramref name="haceEnvio"/> mueve solo la fecha del mensaje.
    /// </summary>
    private async Task<AdjuntoMensaje> AdjuntoAsync(
        DireccionMensaje direccion = DireccionMensaje.Entrante, TimeSpan? haceIngesta = null, TimeSpan haceEnvio = default,
        bool sinIngesta = false, bool isInline = false, byte[]? contenido = null,
        string nombreArchivo = "reconocimiento.pdf", string tipoContenido = "application/pdf")
    {
        var mensaje = new Mensaje(
            Guid.NewGuid(), direccion, CanalConversacion.Correo, "empresa@example.test", "Adjunto", _ahora - haceEnvio);
        contenido ??= CabeceraPdf;
        var url = await _almacen.GuardarAsync(new MemoryStream(contenido), nombreArchivo);
        var adjunto = mensaje.AgregarAdjunto(nombreArchivo, tipoContenido, contenido.Length, url, isInline);
        if (!sinIngesta)
            adjunto.RegistrarIngesta(_ahora - (haceIngesta ?? TimeSpan.Zero));
        _comunicaciones.ListaMensajes.Add(mensaje);
        _comunicaciones.ListaAdjuntosMensaje.Add(adjunto);
        return adjunto;
    }

    [Fact]
    public async Task ComprobacionLocal_rechaza_un_adjunto_vacio_sin_llamar_a_la_IA()
    {
        await AdjuntoAsync(contenido: [], nombreArchivo: "adjunto", tipoContenido: "application/octet-stream");

        await Crear().LeerPendientesAsync(default);

        _router.Llamadas.Should().Be(0);
        _comunicaciones.ListaLecturasVegaAdjunto.Should().ContainSingle().Which.MotivoFallo.Should().Be("Adjunto.ArchivoNoValido");
    }

    [Fact]
    public async Task ComprobacionLocal_rechaza_un_adjunto_demasiado_grande_sin_llamar_a_la_IA()
    {
        var contenido = new byte[LimitesArchivoSubido.TamanoMaximoBytes + 1];
        CabeceraPdf.CopyTo(contenido, 0);
        await AdjuntoAsync(contenido: contenido);

        await Crear().LeerPendientesAsync(default);

        _router.Llamadas.Should().Be(0);
        _comunicaciones.ListaLecturasVegaAdjunto.Should().ContainSingle().Which.MotivoFallo.Should().Be("Adjunto.ArchivoNoValido");
    }

    [Fact]
    public async Task ComprobacionLocal_rechaza_una_firma_que_no_coincide_con_la_extension_sin_llamar_a_la_IA()
    {
        await AdjuntoAsync(contenido: [0xFF, 0xD8, 0xFF]);

        await Crear().LeerPendientesAsync(default);

        _router.Llamadas.Should().Be(0);
        _comunicaciones.ListaLecturasVegaAdjunto.Should().ContainSingle().Which.MotivoFallo.Should().Be("Adjunto.ArchivoNoValido");
    }

    [Fact]
    public async Task ComprobacionLocal_llama_al_router_con_la_sola_cabecera_de_un_PDF()
    {
        await AdjuntoAsync(nombreArchivo: "reconocimiento.PDF");

        (await Crear().LeerPendientesAsync(default)).Should().Be(1);

        _router.Llamadas.Should().Be(1);
    }

    [Fact]
    public async Task ComprobacionLocal_llama_al_router_con_una_imagen_JPEG_con_firma_valida()
    {
        await AdjuntoAsync(contenido: [0xFF, 0xD8, 0xFF], nombreArchivo: "imagen.jpg", tipoContenido: "image/jpeg");

        (await Crear().LeerPendientesAsync(default)).Should().Be(1);

        _router.Llamadas.Should().Be(1);
    }

    [Fact]
    public async Task ComprobacionLocal_deja_que_una_imagen_WebP_llegue_al_router()
    {
        await AdjuntoAsync(contenido: "RIFF\x04\0\0\0WEBP"u8.ToArray(), nombreArchivo: "imagen.webp", tipoContenido: "image/webp");

        (await Crear().LeerPendientesAsync(default)).Should().Be(1);

        _router.Llamadas.Should().Be(1);
    }

    [Fact]
    public async Task Con_Activa_apagada_no_llama_al_router_ni_escribe()
    {
        _activa = false;
        await AdjuntoAsync();

        (await Crear().LeerPendientesAsync(default)).Should().Be(0);

        _router.Llamadas.Should().Be(0);
        _comunicaciones.ListaLecturasVegaAdjunto.Should().BeEmpty();
        _instruccion.Consultas.Should().BeEmpty("Activa se mira antes que Nivel 0 y antes de consultar nada");
    }

    /// <summary>
    /// D1 (a) de DN-K: la lectura en segundo plano se fusiona inactiva. Aunque la puerta compartida con F-05 esté
    /// encendida (por ejemplo, porque un servidor la tenga en true para F-05) y Nivel 0 del Tenant propietario esté
    /// habilitado, sin el interruptor propio no se llama a la IA ni se guarda ninguna lectura.
    /// </summary>
    [Fact]
    public async Task Con_la_puerta_de_F05_encendida_y_el_interruptor_propio_apagado_no_llama_al_router_ni_escribe()
    {
        _activa = true;
        _instruccion.Habilitada = true;
        _lecturaActiva = false;
        _router.Resultado = Result.Exito(Extraccion(90, esCae: true, dni: "12345678-z"));
        await AdjuntoAsync();

        (await Crear().LeerPendientesAsync(default)).Should().Be(0);

        _router.Llamadas.Should().Be(0);
        _comunicaciones.ListaLecturasVegaAdjunto.Should().BeEmpty();
        _repositorio.VecesGuardado.Should().Be(0);
        _instruccion.Consultas.Should().BeEmpty("el interruptor propio se mira antes que Nivel 0 y antes de consultar nada");
    }

    /// <summary>
    /// BAJA 7.1 de la revisión de la PR #2423: el lector repite la comprobación de Nivel 0, así que sin la última aserción
    /// el test seguiría en verde aunque el servicio perdiera su puerta. La puerta del servicio se mira antes de consultar
    /// los adjuntos pendientes (que leen Mensajes); la del lector, ya con el adjunto en la mano.
    /// </summary>
    [Fact]
    public async Task Con_Nivel_0_deshabilitado_no_llama_al_router_ni_escribe()
    {
        _instruccion.Habilitada = false;
        await AdjuntoAsync();

        (await Crear().LeerPendientesAsync(default)).Should().Be(0);

        _router.Llamadas.Should().Be(0);
        _comunicaciones.ListaLecturasVegaAdjunto.Should().BeEmpty();
        _instruccion.Consultas.Should().Equal(_tenant);
        _comunicaciones.ConsultasFueraDeInstantanea.Should().Be(0,
            "con Nivel 0 deshabilitado el servicio no llega a consultar los adjuntos pendientes");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Sin_tope_diario_valido_no_llama_al_router_aunque_todo_este_encendido(int? tope)
    {
        _tope = tope;
        await AdjuntoAsync();

        (await Crear().LeerPendientesAsync(default)).Should().Be(0);

        _router.Llamadas.Should().Be(0);
        _comunicaciones.ListaLecturasVegaAdjunto.Should().BeEmpty();
        _instruccion.Consultas.Should().BeEmpty("el tope se mira, como el interruptor, antes de consultar nada");
    }

    [Fact]
    public async Task Con_tope_N_y_mas_pendientes_lee_exactamente_N_y_avisa()
    {
        _tope = 2;
        for (var i = 0; i < 5; i++)
            await AdjuntoAsync();

        (await Crear().LeerPendientesAsync(default)).Should().Be(2);

        _router.Llamadas.Should().Be(2);
        _comunicaciones.ListaLecturasVegaAdjunto.Should().HaveCount(2);
        var aviso = _logger.Avisos.Should().ContainSingle().Subject;
        aviso["TenantId"].Should().Be(_tenant);
        aviso["TopeDiario"].Should().Be(2);
        aviso["DiaUtc"].Should().Be(DateOnly.FromDateTime(_ahora));
    }

    [Fact]
    public async Task Con_el_tope_a_medio_consumir_lee_solo_lo_que_queda()
    {
        _tope = 3;
        LecturaYaGuardada(_ahora.Date.AddMinutes(1));
        for (var i = 0; i < 5; i++)
            await AdjuntoAsync();

        (await Crear().LeerPendientesAsync(default)).Should().Be(2);

        _router.Llamadas.Should().Be(2);
        _logger.Avisos.Should().ContainSingle();
    }

    /// <summary>
    /// Hallazgo 1 de la revisión puente: un guardado que falla siempre (no un 23505) no deja fila, así que el recuento
    /// de filas no lo ve y el adjunto volvería a Vega cada minuto. La segunda cota, las llamadas de hoy en memoria, lo
    /// para en el tope, tanto si Vega leyó como si devolvió un fallo o lanzó (ronda 2: cada rama registra su llamada).
    /// </summary>
    [Theory]
    [InlineData("exito")]
    [InlineData("fallo")]
    [InlineData("excepcion")]
    public async Task Un_guardado_que_falla_siempre_no_deja_pasar_del_tope_de_llamadas(string respuestaDeVega)
    {
        _tope = 2;
        _repositorio.FallaSiempre = true;
        if (respuestaDeVega == "fallo")
            _router.Resultado = Result.Fallo<ExtraccionEstructuradaDto>(Error.Crear("DocumentAI.SinProveedor", "Sin proveedor."));
        else if (respuestaDeVega == "excepcion")
            _router.Excepcion = new TimeoutException("Vega no responde.");
        await AdjuntoAsync();

        var fallos = 0;
        for (var ciclo = 0; ciclo < 4; ciclo++)
        {
            try
            {
                await Crear().LeerPendientesAsync(default);
            }
            catch (InvalidOperationException)
            {
                // El hosted service registra el fallo del Tenant y sigue; aquí basta con absorberlo.
                fallos++;
            }
        }

        fallos.Should().Be(2);

        _router.Llamadas.Should().Be(2, "cada ciclo vuelve a leer el mismo adjunto, pero solo hasta el tope");
        _comunicaciones.ListaLecturasVegaAdjunto.Should().BeEmpty();
    }

    /// <summary>Ronda 2: con un tope de int.MaxValue, «cupo + 1» no debe desbordar y dejar el lote sin leer.</summary>
    [Fact]
    public async Task Un_tope_de_int_MaxValue_lee_el_lote_sin_desbordar()
    {
        _tope = int.MaxValue;
        await AdjuntoAsync();
        await AdjuntoAsync();

        (await Crear().LeerPendientesAsync(default)).Should().Be(2);

        _router.Llamadas.Should().Be(2);
        _logger.Avisos.Should().BeEmpty();
    }

    [Fact]
    public async Task Con_tantos_pendientes_como_tope_los_lee_todos_sin_avisar()
    {
        _tope = 3;
        for (var i = 0; i < 3; i++)
            await AdjuntoAsync();

        (await Crear().LeerPendientesAsync(default)).Should().Be(3);

        _router.Llamadas.Should().Be(3);
        _logger.Avisos.Should().BeEmpty("el tope no ha dejado ningún adjunto sin leer");
    }

    /// <summary>
    /// La lectura en segundo plano solo la consume el reparto, que deja fuera las imágenes en línea: leerlas gastaría el tope
    /// diario en firmas sin que nadie viera el resultado. Un DNI pegado lo lee Vega a demanda, al pulsar «Actualizar
    /// documentación» en el adjunto del mensaje (DetectarActualizacionDocumentoDesdeAdjunto).
    /// </summary>
    [Fact]
    public async Task No_lee_las_imagenes_en_linea_y_no_gasta_el_tope_en_ellas()
    {
        // Tope de 1 y la imagen en línea ingerida antes (la lectura va por orden de ingesta): si consumiera cupo, el adjunto real
        // quedaría fuera del tope y no se leería.
        _tope = 1;
        await AdjuntoAsync(haceIngesta: TimeSpan.FromMinutes(1), isInline: true);
        var adjuntado = await AdjuntoAsync();

        (await Crear().LeerPendientesAsync(default)).Should().Be(1);

        _router.Llamadas.Should().Be(1);
        _comunicaciones.ListaLecturasVegaAdjunto.Should().ContainSingle().Which.AdjuntoMensajeId.Should().Be(adjuntado.Id);
    }

    [Fact]
    public async Task Con_el_tope_ya_consumido_hoy_por_leidas_y_fallidas_no_llama_al_router()
    {
        _tope = 2;
        LecturaYaGuardada(_ahora.Date);
        LecturaYaGuardada(_ahora, fallida: true);
        await AdjuntoAsync();

        (await Crear().LeerPendientesAsync(default)).Should().Be(0);

        _router.Llamadas.Should().Be(0);
        _comunicaciones.ListaLecturasVegaAdjunto.Should().HaveCount(2);
        _logger.Avisos.Should().ContainSingle();
    }

    [Fact]
    public async Task Las_lecturas_de_ayer_no_cuentan_para_el_tope_de_hoy()
    {
        _tope = 2;
        LecturaYaGuardada(_ahora.Date.AddTicks(-1));
        LecturaYaGuardada(_ahora.Date.AddHours(-3), fallida: true);
        await AdjuntoAsync();
        await AdjuntoAsync();

        (await Crear().LeerPendientesAsync(default)).Should().Be(2);

        _router.Llamadas.Should().Be(2);
        _logger.Avisos.Should().BeEmpty();
    }

    /// <summary>
    /// El servicio es scoped (un ámbito por Tenant y ciclo de un minuto): el aviso no se repite en cada ciclo del mismo
    /// día porque su estado vive en el singleton <see cref="AvisosTopeLecturaVegaAdjunto"/>; al día siguiente, sí.
    /// </summary>
    [Fact]
    public async Task El_aviso_del_tope_sale_una_vez_por_Tenant_y_dia()
    {
        _tope = 1;
        for (var i = 0; i < 4; i++)
            await AdjuntoAsync();

        (await Crear().LeerPendientesAsync(default)).Should().Be(1);
        (await Crear().LeerPendientesAsync(default)).Should().Be(0);
        (await Crear().LeerPendientesAsync(default)).Should().Be(0);
        _logger.Avisos.Should().ContainSingle();

        _reloj.Ahora = _ahora.Date.AddDays(1);
        (await Crear().LeerPendientesAsync(default)).Should().Be(1);
        _router.Llamadas.Should().Be(2);
        _logger.Avisos.Should().HaveCount(2, "otro día UTC, otro aviso");
    }

    /// <summary>
    /// BAJA 5.1 de la revisión de la PR #2423: si otra réplica guardó antes la lectura de un adjunto (23505 del índice
    /// único, que el repositorio traduce a <c>false</c>), el lote sigue con el adjunto siguiente.
    /// </summary>
    [Fact]
    public async Task Una_lectura_que_ya_existia_no_corta_el_resto_del_lote()
    {
        var yaLeido = await AdjuntoAsync();
        var siguiente = await AdjuntoAsync();
        _repositorio.YaExistentes.Add(yaLeido.Id);

        (await Crear().LeerPendientesAsync(default)).Should().Be(1);

        _router.Llamadas.Should().Be(2);
        _repositorio.VecesGuardado.Should().Be(2);
        _comunicaciones.ListaLecturasVegaAdjunto.Should().ContainSingle().Which.AdjuntoMensajeId.Should().Be(siguiente.Id);
    }

    [Fact]
    public async Task Con_todo_encendido_guarda_la_lectura_con_EsCae_confianza_y_dueno_unico_por_DNI()
    {
        var tipo = new TipoDocumento("Reconocimiento médico", 12, true, 0, AmbitoAplicacion.Trabajador);
        _tipos.ListaTiposDocumento.Add(tipo);
        var trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Ana", "Pérez", "12345678Z");
        _trabajadores.ListaTrabajadores.Add(trabajador);
        _router.Resultado = Result.Exito(Extraccion(90, esCae: true, dni: "12345678-z"));
        var adjunto = await AdjuntoAsync();

        (await Crear().LeerPendientesAsync(default)).Should().Be(1);

        var lectura = _comunicaciones.ListaLecturasVegaAdjunto.Should().ContainSingle().Subject;
        lectura.AdjuntoMensajeId.Should().Be(adjunto.Id);
        lectura.Resultado.Should().Be(ResultadoLecturaVegaAdjunto.Leida);
        lectura.EsCae.Should().BeTrue();
        lectura.Confianza.Should().Be(90);
        lectura.TipoDocumentoPropuestoId.Should().Be(tipo.Id);
        lectura.DuenoTrabajadorId.Should().Be(trabajador.Id);
        lectura.DuenoEmpresaId.Should().BeNull();
        _repositorio.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Dos_trabajadores_con_el_mismo_DNI_dejan_la_lectura_sin_dueno()
    {
        _tipos.ListaTiposDocumento.Add(new TipoDocumento("Reconocimiento médico", 12, true, 0, AmbitoAplicacion.Trabajador));
        _trabajadores.ListaTrabajadores.Add(Trabajador.DeEmpresa(Guid.NewGuid(), "Ana", "Pérez", "12345678Z"));
        _trabajadores.ListaTrabajadores.Add(Trabajador.DeEmpresa(Guid.NewGuid(), "Ana", "Pérez", "12345678Z"));
        _router.Resultado = Result.Exito(Extraccion(90, esCae: true, dni: "12345678Z"));
        await AdjuntoAsync();

        await Crear().LeerPendientesAsync(default);

        var lectura = _comunicaciones.ListaLecturasVegaAdjunto.Should().ContainSingle().Subject;
        lectura.DuenoTrabajadorId.Should().BeNull();
        lectura.TieneDuenoUnico.Should().BeFalse();
    }

    [Fact]
    public async Task Por_debajo_de_70_guarda_EsCae_y_confianza_sin_tipo_ni_dueno()
    {
        _router.Resultado = Result.Exito(Extraccion(40, esCae: false, dni: "12345678Z"));
        await AdjuntoAsync();

        await Crear().LeerPendientesAsync(default);

        var lectura = _comunicaciones.ListaLecturasVegaAdjunto.Should().ContainSingle().Subject;
        lectura.EsCae.Should().BeFalse();
        lectura.Confianza.Should().Be(40);
        lectura.TipoDocumentoPropuestoId.Should().BeNull();
        lectura.TieneDuenoUnico.Should().BeFalse();
    }

    [Fact]
    public async Task La_segunda_pasada_no_vuelve_a_leer_ni_a_escribir()
    {
        await AdjuntoAsync();
        var servicio = Crear();

        (await servicio.LeerPendientesAsync(default)).Should().Be(1);
        (await servicio.LeerPendientesAsync(default)).Should().Be(0);

        _router.Llamadas.Should().Be(1);
        _comunicaciones.ListaLecturasVegaAdjunto.Should().ContainSingle();
    }

    [Fact]
    public async Task Un_fallo_del_router_se_guarda_como_lectura_fallida_sin_propagarse()
    {
        _router.Resultado = Result.Fallo<ExtraccionEstructuradaDto>(Error.Crear("DocumentAI.SinProveedor", "Sin proveedor."));
        var conFallo = await AdjuntoAsync();
        var servicio = Crear();

        await servicio.Invoking(s => s.LeerPendientesAsync(default)).Should().NotThrowAsync();

        var lectura = _comunicaciones.ListaLecturasVegaAdjunto.Should().ContainSingle().Subject;
        lectura.AdjuntoMensajeId.Should().Be(conFallo.Id);
        lectura.Resultado.Should().Be(ResultadoLecturaVegaAdjunto.Fallida);
        lectura.MotivoFallo.Should().Be("DocumentAI.SinProveedor");
    }

    /// <summary>No se llamó a Vega: guardarlo como lectura fallida dejaría el adjunto sin leer para siempre.</summary>
    [Fact]
    public async Task Sin_lecturas_de_pago_en_el_Tenant_corta_la_pasada_y_los_adjuntos_siguen_pendientes()
    {
        var hayCupo = _router.Resultado;
        _router.Resultado = Result.Fallo<ExtraccionEstructuradaDto>(LimitesLecturasIa.DelTenant());
        await AdjuntoAsync();
        await AdjuntoAsync();

        (await Crear().LeerPendientesAsync(default)).Should().Be(0);

        _router.Llamadas.Should().Be(1, "los demás tendrían la misma respuesta");
        _comunicaciones.ListaLecturasVegaAdjunto.Should().BeEmpty();

        _router.Resultado = hayCupo;
        (await Crear().LeerPendientesAsync(default)).Should().Be(2);
    }

    [Fact]
    public async Task Un_archivo_que_agoto_sus_lecturas_se_da_por_fallido_sin_gastar_el_tope_de_Vega_ni_parar_a_los_demas()
    {
        _tope = 2;
        var hayCupo = _router.Resultado;
        _router.Resultado = Result.Fallo<ExtraccionEstructuradaDto>(LimitesLecturasIa.DelDocumento());
        var repetido = await AdjuntoAsync();
        (await Crear().LeerPendientesAsync(default)).Should().Be(1);
        _comunicaciones.ListaLecturasVegaAdjunto.Should().ContainSingle().Which.AdjuntoMensajeId.Should().Be(repetido.Id);
        _avisos.LlamadasDe(_tenant, DateOnly.FromDateTime(_reloj.Ahora)).Should().Be(0);

        _router.Resultado = hayCupo;
        await AdjuntoAsync();
        await AdjuntoAsync();
        (await Crear().LeerPendientesAsync(default)).Should().Be(2, "el tope de dos sigue entero");
    }

    [Theory]
    [InlineData(LimitesLecturasIa.CodigoDocumento, 2, 0)]
    [InlineData(LimitesLecturasIa.CodigoTenant, 0, 0)]
    [InlineData("DocumentAI.SinProveedor", 2, 1)]
    [InlineData(null, 2, 1)]
    public async Task Solo_se_avisa_del_tope_de_Vega_si_la_pasada_lo_gasto(string? fallo, int guardadas, int avisos)
    {
        _tope = 2;
        if (fallo is not null)
            _router.Resultado = Result.Fallo<ExtraccionEstructuradaDto>(Error.Crear(fallo, "Fallo controlado"));
        for (var i = 0; i < 3; i++)
            await AdjuntoAsync();
        var registro = new RegistroQueCapturaTodo<LecturaVegaAdjuntosEntrantesService>();

        (await Crear(registro: registro).LeerPendientesAsync(default)).Should().Be(guardadas);

        registro.Entradas.Count(e => e.Contenido.Contains("alcanzó su tope diario")).Should().Be(avisos);
    }

    [Fact]
    public async Task Si_no_consta_que_terminara_la_lectura_su_reserva_espera_a_que_conste()
    {
        var presupuesto = new PresupuestoMemoriaDocumentos(Options.Create(new OpcionesPresupuestoMemoriaDocumentos()), TimeProvider.System);
        var terminacion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _router.Excepcion = new CaeManager.Application.HerramientasPdf.EntradaPdfRetenidaException(terminacion.Task);
        await AdjuntoAsync();

        await Crear(presupuesto).LeerPendientesAsync(default);

        _router.Llamadas.Should().Be(1);
        presupuesto.Reservado.Should().BePositive();
        terminacion.SetResult(true);
        SpinWait.SpinUntil(() => presupuesto.Reservado == 0, TimeSpan.FromSeconds(10)).Should().BeTrue();
    }

    [Fact]
    public async Task Una_excepcion_del_router_devuelve_la_reserva_y_se_guarda_como_lectura_fallida()
    {
        var presupuesto = new PresupuestoMemoriaDocumentos(Options.Create(new OpcionesPresupuestoMemoriaDocumentos()), TimeProvider.System);
        long reservadoDuranteElAnalisis = 0;
        _router.AlLlamar = () => reservadoDuranteElAnalisis = presupuesto.Reservado;
        const string correoPersonal = "persona@ejemplo.test";
        _router.Excepcion = new HttpRequestException(correoPersonal);
        var adjunto = await AdjuntoAsync();
        var registro = new RegistroQueCapturaTodo<LecturaVegaAdjuntosEntrantesService>();

        await Crear(presupuesto, registro).Invoking(s => s.LeerPendientesAsync(default)).Should().NotThrowAsync();

        _router.Llamadas.Should().Be(1);
        reservadoDuranteElAnalisis.Should().Be(CabeceraPdf.Length * LecturaAlmacenadaParaAnalisis.FactorMemoriaAnalisis);
        presupuesto.Reservado.Should().Be(0);
        _comunicaciones.ListaLecturasVegaAdjunto.Should().ContainSingle()
            .Which.MotivoFallo.Should().Be(LecturaVegaAdjuntosEntrantesService.MotivoExcepcion);
        registro.DebeEstarLimpioDeDatosPersonales(correoPersonal);
        registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning).Which.Contenido.Should()
            .Contain($"Vega no pudo leer el adjunto {adjunto.Id}; se guarda como lectura fallida.")
            .And.Contain($"AdjuntoId={adjunto.Id}").And.Contain("Diagnostico=HttpRequestException");
    }

    /// <summary>
    /// La cancelación llega durante la llamada al router, con el token aún vivo al entrar en el bucle: así la prueba
    /// pasa por el <c>catch (OperationCanceledException)</c>. Sin él, el <c>catch</c> general la guardaría como lectura
    /// fallida y la tragaría.
    /// </summary>
    [Fact]
    public async Task Una_cancelacion_durante_la_lectura_se_propaga_sin_guardar_nada()
    {
        await AdjuntoAsync();
        using var cancelado = new CancellationTokenSource();
        _router.AlLlamar = () =>
        {
            cancelado.Cancel();
            throw new OperationCanceledException(cancelado.Token);
        };

        await Crear().Invoking(s => s.LeerPendientesAsync(cancelado.Token)).Should().ThrowAsync<OperationCanceledException>();

        _router.Llamadas.Should().Be(1);
        _comunicaciones.ListaLecturasVegaAdjunto.Should().BeEmpty();
    }

    [Fact]
    public async Task La_ventana_se_mide_con_la_hora_de_ingesta_y_no_con_la_de_envio()
    {
        var enviadoHaceDiasIngeridoAhora = await AdjuntoAsync(haceEnvio: TimeSpan.FromDays(5));
        await AdjuntoAsync(haceIngesta: LecturaVegaAdjuntosEntrantesService.VentanaDeLectura + TimeSpan.FromMinutes(1));
        await AdjuntoAsync(sinIngesta: true);

        (await Crear().LeerPendientesAsync(default)).Should().Be(1);

        _router.Llamadas.Should().Be(1);
        _comunicaciones.ListaLecturasVegaAdjunto.Should().ContainSingle()
            .Which.AdjuntoMensajeId.Should().Be(enviadoHaceDiasIngeridoAhora.Id,
                "uno ingerido fuera de la ventana o sin hora de ingesta (anterior a la columna) no se lee");
    }

    [Fact]
    public async Task No_lee_los_adjuntos_que_ya_no_estan_pendientes_de_reparto()
    {
        var rechazado = await AdjuntoAsync();
        rechazado.Rechazar("No es documentación", Guid.NewGuid(), DateTime.UtcNow);
        var descartado = await AdjuntoAsync();
        descartado.Descartar(Guid.NewGuid(), DateTime.UtcNow);
        var asignado = await AdjuntoAsync();
        asignado.MarcarAsignado(Guid.NewGuid(), Guid.NewGuid(), DateTime.UtcNow);

        (await Crear().LeerPendientesAsync(default)).Should().Be(0);

        _router.Llamadas.Should().Be(0);
        _comunicaciones.ListaLecturasVegaAdjunto.Should().BeEmpty();
    }

    [Fact]
    public async Task La_apertura_espera_hueco_en_el_presupuesto_antes_de_llamar_al_router()
    {
        var presupuesto = new PresupuestoMemoriaDocumentos(
            Options.Create(new OpcionesPresupuestoMemoriaDocumentos { EsperaMaxima = TimeSpan.FromMinutes(1) }), TimeProvider.System);
        _almacen = new AlmacenQueEsperaMemoria(presupuesto);
        await AdjuntoAsync();
        using var ocupado = await presupuesto.ReservarAsync(presupuesto.Maximo);

        var lectura = Crear(presupuesto).LeerPendientesAsync(default);

        presupuesto.EnEspera.Should().Be(1);
        _router.Llamadas.Should().Be(0);
        ocupado.Dispose();
        (await lectura.WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(1);
        _router.Llamadas.Should().Be(1);
    }

    [Fact]
    public async Task Sin_hueco_en_el_presupuesto_de_memoria_para_sin_escribir_y_el_adjunto_sigue_pendiente()
    {
        // Con el tope justo: si la reserva fallida contara como llamada a Vega, la segunda pasada leería solo uno.
        _tope = 2;
        _presupuestoBytes = 1;
        await AdjuntoAsync();
        await AdjuntoAsync();

        (await Crear().LeerPendientesAsync(default)).Should().Be(0);

        _router.Llamadas.Should().Be(0, "el archivo no se copió: la reserva falló antes");
        _comunicaciones.ListaLecturasVegaAdjunto.Should().BeEmpty("se reintenta en la siguiente pasada");

        _presupuestoBytes = 1L << 34;
        (await Crear().LeerPendientesAsync(default)).Should().Be(2);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task Una_lectura_que_se_queda_a_medias_cuenta_para_el_tope_solo_si_se_pago_alguna_pagina(bool pagada, int llamadas)
    {
        _router.Excepcion = new ProcesoPdfInterrumpidoException(conLecturaPagada: pagada);
        await AdjuntoAsync();

        (await Crear().LeerPendientesAsync(default)).Should().Be(1);

        _avisos.LlamadasDe(_tenant, DateOnly.FromDateTime(_reloj.Ahora)).Should().Be(llamadas);
        _comunicaciones.ListaLecturasVegaAdjunto.Should().ContainSingle()
            .Which.MotivoFallo.Should().Be(LecturaVegaAdjuntosEntrantesService.MotivoExcepcion);
    }

    [Fact]
    public async Task Un_documento_de_Empresa_fija_el_dueno_por_CIF_unico()
    {
        var tipo = new TipoDocumento("Certificado de la Seguridad Social", 1, true, 0, AmbitoAplicacion.Empresa);
        _tipos.ListaTiposDocumento.Add(tipo);
        var empresa = new Empresa("Contratista de prueba", "B12345674");
        _empresas.ListaEmpresas.Add(empresa);
        _empresas.ListaEmpresas.Add(new Empresa("Otra empresa", "B87654323"));
        _router.Resultado = Result.Exito(new ExtraccionEstructuradaDto(
            "Certificado de la Seguridad Social", new Dictionary<string, string?> { ["cifEmpresa"] = "b-12345674" }, 85, null,
            EsDocumentoCae: true));
        await AdjuntoAsync();

        await Crear().LeerPendientesAsync(default);

        var lectura = _comunicaciones.ListaLecturasVegaAdjunto.Should().ContainSingle().Subject;
        lectura.TipoDocumentoPropuestoId.Should().Be(tipo.Id);
        lectura.DuenoEmpresaId.Should().Be(empresa.Id);
        lectura.DuenoTrabajadorId.Should().BeNull();
    }

    [Fact]
    public async Task Dos_empresas_con_el_mismo_CIF_dejan_la_lectura_sin_dueno()
    {
        _tipos.ListaTiposDocumento.Add(new TipoDocumento("Certificado de la Seguridad Social", 1, true, 0, AmbitoAplicacion.Empresa));
        _empresas.ListaEmpresas.Add(new Empresa("Contratista de prueba", "B12345674"));
        _empresas.ListaEmpresas.Add(new Empresa("Contratista duplicada", "B12345674"));
        _router.Resultado = Result.Exito(new ExtraccionEstructuradaDto(
            "Certificado de la Seguridad Social", new Dictionary<string, string?> { ["cifEmpresa"] = "B12345674" }, 85, null,
            EsDocumentoCae: true));
        await AdjuntoAsync();

        await Crear().LeerPendientesAsync(default);

        _comunicaciones.ListaLecturasVegaAdjunto.Should().ContainSingle().Which.TieneDuenoUnico.Should().BeFalse();
    }

    [Fact]
    public async Task La_lectura_en_segundo_plano_no_usa_la_cache_documental()
    {
        await AdjuntoAsync();

        await Crear().LeerPendientesAsync(default);

        _router.UsosDeCache.Should().Equal(false);
    }

    [Fact]
    public async Task Decide_con_el_Tenant_ambiente_y_no_lee_los_adjuntos_que_se_envian()
    {
        await AdjuntoAsync(DireccionMensaje.Saliente);

        (await Crear().LeerPendientesAsync(default)).Should().Be(0);

        _instruccion.Consultas.Should().AllBeEquivalentTo(_tenant).And.NotBeEmpty();
        _router.Llamadas.Should().Be(0);
        _comunicaciones.ListaLecturasVegaAdjunto.Should().BeEmpty();
    }

    private static ExtraccionEstructuradaDto Extraccion(int confianza, bool? esCae, string? dni) =>
        new("Reconocimiento médico", new Dictionary<string, string?> { ["documentoIdentidadTrabajador"] = dni },
            confianza, null, EsDocumentoCae: esCae);

    private sealed class Instruccion : IInstruccionTratamientoIaService
    {
        public bool Habilitada { get; set; } = true;
        public List<Guid> Consultas { get; } = [];

        public Task<bool> EstaHabilitadaAsync(Guid tenantId, CancellationToken cancellationToken = default)
        {
            Consultas.Add(tenantId);
            return Task.FromResult(Habilitada);
        }
    }

    private sealed class Tenant(Guid id) : ITenantActual
    {
        public Guid? TenantId => id;
    }

    /// <summary>
    /// Doble del repositorio: guarda en la lista del contexto falso y, para los adjuntos de <see cref="YaExistentes"/>,
    /// devuelve <c>false</c> sin guardar, como el repositorio real ante el 23505 del índice único (otra réplica ya la
    /// guardó). La traducción del 23505 en sí necesita PostgreSQL: no se prueba aquí.
    /// </summary>
    private sealed class Repositorio(ComunicacionesQueryContextFalso contexto) : ILecturaVegaAdjuntoRepository
    {
        public HashSet<Guid> YaExistentes { get; } = [];
        public int VecesGuardado { get; private set; }

        /// <summary>Un guardado que falla siempre con algo que no es el 23505 (sin GRANT, una política que rechaza la fila).</summary>
        public bool FallaSiempre { get; set; }

        public Task<bool> GuardarSiNoExisteAsync(LecturaVegaAdjunto lectura, CancellationToken cancellationToken = default)
        {
            VecesGuardado++;
            if (FallaSiempre)
                throw new InvalidOperationException("42501 simulado");
            if (YaExistentes.Contains(lectura.AdjuntoMensajeId))
                return Task.FromResult(false);
            contexto.ListaLecturasVegaAdjunto.Add(lectura);
            return Task.FromResult(true);
        }
    }

    private sealed class RelojFijo(DateTime ahora) : TimeProvider
    {
        public DateTime Ahora { get; set; } = ahora;
        public override DateTimeOffset GetUtcNow() => new(Ahora, TimeSpan.Zero);
    }

    /// <summary>Guarda las propiedades estructuradas de los avisos (Warning sin excepción) que emite el servicio.</summary>
    private sealed class LoggerCaptura : ILogger<LecturaVegaAdjuntosEntrantesService>
    {
        public List<Dictionary<string, object?>> Avisos { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning && exception is null && state is IReadOnlyList<KeyValuePair<string, object?>> propiedades)
                Avisos.Add(propiedades.ToDictionary(p => p.Key, p => p.Value));
        }
    }

    private sealed class AlmacenQueEsperaMemoria(PresupuestoMemoriaDocumentos presupuesto) : FileStorageServiceFalso, IFileStorageService
    {
        async Task<Stream> IFileStorageService.AbrirAsync(string identificador, CancellationToken cancellationToken)
        {
            using var reserva = await presupuesto.ReservarAsync(1, cancellationToken);
            return await base.AbrirAsync(identificador, cancellationToken);
        }

        Task<Stream> IFileStorageService.AbrirHastaAsync(string identificador, long maximoBytes, CancellationToken cancellationToken) =>
            throw new PresupuestoMemoriaAgotadoException();
    }

    private sealed class RouterContado : IDocumentAIRouterService
    {
        public Result<ExtraccionEstructuradaDto> Resultado { get; set; } =
            Result.Exito(new ExtraccionEstructuradaDto(null, new Dictionary<string, string?>(), 80, null, EsDocumentoCae: true));

        public Exception? Excepcion { get; set; }
        public Action? AlLlamar { get; set; }
        public int Llamadas { get; private set; }
        public List<bool> UsosDeCache { get; } = [];

        public Task<Result<ExtraccionEstructuradaDto>> ProcesarAsync(
            byte[] contenido, string nombreArchivo, string tipoEsperado, Guid? documentoId = null, CancellationToken cancellationToken = default, bool usarCache = true)
        {
            Llamadas++;
            UsosDeCache.Add(usarCache);
            AlLlamar?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            if (Excepcion is not null)
                throw Excepcion;
            return Task.FromResult(Resultado);
        }
    }
}
