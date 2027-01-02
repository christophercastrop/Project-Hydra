using CaeManager.Domain.Common;
using System.IO.Compression;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos.PaqueteDocumental;
using CaeManager.Application.Empresas.PaqueteDocumental;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Comunicaciones;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.Plataforma;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Application.Comunicaciones.Commands.EnviarMensajeNuevo;
using CaeManager.Application.Visitas.Commands.EnviarPaqueteAcreditacionVisita;
using CaeManager.Application.Visitas;
using CaeManager.Application.Visitas.PaqueteDocumental;
using CaeManager.Application.Visitas.Queries.ObtenerPaqueteDocumentalVisita;
using CaeManager.Application.Visitas.Queries.ObtenerSolicitudAccesoCorreo;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Plantillas;
using CaeManager.Domain.Plataforma;
using CaeManager.Domain.RelacionesEmpresariales;
using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Visitas;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace CaeManager.Application.Tests.Visitas;

/// <summary>
/// Regla del propietario (2026-09-20, precisada el 2026-10-01) para el zip que sale hacia el
/// Cliente empresarial: se envían los documentos vigentes, uno por titular y tipo, y de las
/// copias vigentes de un tipo la de FechaEmision más reciente (aunque otra venza más tarde);
/// nunca los vencidos. «Sin confirmar» y «No caduca» son vigentes y entran.
/// Los documentos de un Trabajador de una Empresa subcontratista dejan de entrar al cerrar su
/// Relación Empresarial con la Empresa titular del Centro de Trabajo, aunque siga vinculado a la Visita.
///
/// Antes de este cambio el servicio filtraba solo por «tiene archivo», así que
/// viajaban los vencidos y todas las copias repetidas (el colisionador de nombres
/// las apilaba como «X (2)», «X (3)»). Cada test observa el CONTENIDO del zip, no el
/// recuento del correo: es lo que llega al tercero.
/// </summary>
public class PaqueteDocumentalVisitaServiceTests
{
    private static readonly DateOnly Hoy = DiaDeNegocio.Hoy();
    private static readonly Guid ClienteEmpresarial = Guid.NewGuid();

    private readonly VisitasQueryContextFalso _visitas = new();
    private readonly CentrosQueryContextFalso _centros = new();
    private readonly DocumentosQueryContextFalso _documentos = new();
    private readonly TiposDocumentoQueryContextFalso _tipos = new();
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly TrabajadoresQueryContextFalso _trabajadores = new();
    private readonly PlantillasQueryContextFalso _plantillas = new();
    private readonly ConversacionRepositorioFalso _conversaciones = new();
    private readonly FileStorageServiceFalso _almacenamiento = new();
    private readonly LoggerCaptura _logger = new();
    private readonly RegistroAccesoQueAnota _registro = new();
    private readonly UnitOfWorkFalso _unitOfWork = new();
    private readonly DescarteConGancho _descarte = new();
    private readonly ComunicacionesQueryContextFalso _comunicaciones = new();

    /// <summary>Quien crea la Visita solo alcanza el Cliente empresarial de la conversación.</summary>
    private readonly AlcanceMemoizadoFalso _alcance = new(
        new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [ClienteEmpresarial]));

    private bool _tenantSoloInbound;
    private long _maximoBytesZip = ArmadoPaqueteDocumental.MaximoBytes;

    private readonly Empresa _empresa = new("Contratista Demo SL", "B12345674");
    private readonly Centro _centro;
    private readonly Visita _visita;
    private readonly Conversacion _conversacion = new("Solicitud de visita", ClienteEmpresarial);

    /// <summary>El mensaje del que nació la sugerencia. Solo está en la «base»: la conversación cargada empieza sin mensajes.</summary>
    private readonly Mensaje _solicitud;
    private readonly TipoDocumento _reconocimiento = NuevoTipo("Reconocimiento médico", AmbitoAplicacion.Trabajador);
    private readonly TipoDocumento _epi = NuevoTipo("Entrega de EPI", AmbitoAplicacion.Trabajador);
    private readonly TipoDocumento _formacion = NuevoTipo("Formación 60h", AmbitoAplicacion.Trabajador);
    private readonly TipoDocumento _seguro = NuevoTipo("Seguro RC", AmbitoAplicacion.Empresa);
    private readonly Trabajador _ana;
    private readonly Trabajador _luis;

    public PaqueteDocumentalVisitaServiceTests()
    {
        _centro = new Centro(Guid.NewGuid(), _empresa.Id, "Nave Norte");
        _visita = new Visita(_centro.Id, Hoy.AddDays(1), Hoy.AddDays(2), null);
        _ana = Trabajador.DeEmpresa(_empresa.Id, "Ana", "Garcia", "12345678Z");
        _luis = Trabajador.DeEmpresa(_empresa.Id, "Luis", "Perez", "77189989B");

        _visitas.ListaVisitas.Add(_visita);
        _visitas.ListaVisitasTrabajadores.Add(new VisitaTrabajador(_visita.Id, _ana.Id));
        _visitas.ListaVisitasTrabajadores.Add(new VisitaTrabajador(_visita.Id, _luis.Id));
        _centros.ListaCentros.Add(_centro);
        _empresas.ListaEmpresas.Add(_empresa);
        _trabajadores.ListaTrabajadores.AddRange([_ana, _luis]);
        _tipos.ListaTiposDocumento.AddRange([_reconocimiento, _epi, _formacion, _seguro]);
        _conversaciones.Conversaciones.Add(_conversacion);
        _solicitud = new Mensaje(
            _conversacion.Id, DireccionMensaje.Entrante, _conversacion.Canal, "coordinacion@ejemplo.test", "<p>Solicitud</p>", DateTime.UtcNow);
        _comunicaciones.ListaMensajes.Add(_solicitud);
    }

    [Fact]
    public async Task No_envia_el_documento_vencido_y_si_los_vigentes()
    {
        DocumentoDeTrabajador(_ana, _reconocimiento, emision: Hoy.AddDays(-400), vigencia: VigenciaDocumento.VenceEl(Hoy.AddDays(-1)), contenido: "vencido");
        DocumentoDeTrabajador(_ana, _epi, emision: Hoy.AddDays(-30), vigencia: VigenciaDocumento.VenceEl(Hoy.AddDays(300)), contenido: "epi-vigente");

        await GenerarAsync();

        var zip = LeerZip();
        zip.Should().ContainSingle().Which.Value.Should().Be("epi-vigente");
        zip.Keys.Should().NotContain(n => n.Contains("Reconocimiento"), "el vencido nunca viaja «por si acaso»");
    }

    [Fact]
    public async Task Un_documento_sustituido_es_historial_y_no_viaja_aunque_sea_vigente_y_de_emision_mas_reciente()
    {
        // D5 (2026-10-03): subir un documento anterior al que ya estaba en uso lo deja nacer sustituido. Aquí el sustituido
        // es vigente y el de emisión más reciente: sin el filtro de operativos ganaría la elección y viajaría él.
        var enUso = DocumentoDeTrabajador(_ana, _reconocimiento, emision: Hoy.AddDays(-100), vigencia: VigenciaDocumento.VenceEl(Hoy.AddDays(200)), contenido: "en-uso");
        var historial = DocumentoDeTrabajador(_ana, _reconocimiento, emision: Hoy.AddDays(-5), vigencia: VigenciaDocumento.VenceEl(Hoy.AddDays(400)), contenido: "sustituido");
        historial.SustituirPor(enUso, MotivoSustitucionDocumento.SubidaNueva, DateTime.UtcNow);

        await GenerarAsync();

        LeerZip().Should().ContainSingle().Which.Value.Should().Be("en-uso");
    }

    [Fact]
    public async Task Un_documento_sustituido_vigente_no_viaja_si_el_operativo_esta_vencido()
    {
        // El operativo (vencido) no viaja y el sustituido (vigente en fecha) tampoco: no hay nada vigente en uso.
        var vencido = DocumentoDeTrabajador(_ana, _reconocimiento, emision: Hoy.AddDays(-10), vigencia: VigenciaDocumento.VenceEl(Hoy.AddDays(-1)), contenido: "operativo-vencido");
        var otroTipo = DocumentoDeTrabajador(_ana, _epi, emision: Hoy.AddDays(-400), vigencia: VigenciaDocumento.VenceEl(Hoy.AddDays(200)), contenido: "otro-tipo");
        var anterior = DocumentoDeTrabajador(_ana, _reconocimiento, emision: Hoy.AddDays(-300), vigencia: VigenciaDocumento.VenceEl(Hoy.AddDays(200)), contenido: "sustituido-vigente");
        anterior.SustituirPor(vencido, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);

        await GenerarAsync();

        LeerZip().Should().ContainSingle().Which.Value.Should().Be("otro-tipo");
        otroTipo.EstaSustituido.Should().BeFalse("control: el documento del otro tipo sigue operativo");
    }

    [Fact]
    public async Task Un_documento_que_vence_hoy_todavia_es_vigente_y_uno_que_vencio_ayer_no()
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojDeEnvio(Hoy));
        // Frontera exacta de «Vencido» (FechaVencimiento < hoy): un mutante <= dejaría fuera el de hoy.
        DocumentoDeTrabajador(_ana, _reconocimiento, emision: Hoy.AddDays(-365), vigencia: VigenciaDocumento.VenceEl(Hoy), contenido: "vence-hoy");
        DocumentoDeTrabajador(_ana, _epi, emision: Hoy.AddDays(-365), vigencia: VigenciaDocumento.VenceEl(Hoy.AddDays(-1)), contenido: "vencio-ayer");

        await GenerarAsync();

        LeerZip().Should().ContainSingle().Which.Value.Should().Be("vence-hoy");
    }

    [Fact]
    public async Task Los_estados_proximo_y_urgente_siguen_siendo_vigentes()
    {
        // Vencen en 3 y 25 días: caen en Urgente/Próximo con los umbrales por defecto y aun así se envían.
        DocumentoDeTrabajador(_ana, _reconocimiento, emision: Hoy.AddDays(-300), vigencia: VigenciaDocumento.VenceEl(Hoy.AddDays(3)), contenido: "urgente");
        DocumentoDeTrabajador(_ana, _epi, emision: Hoy.AddDays(-300), vigencia: VigenciaDocumento.VenceEl(Hoy.AddDays(25)), contenido: "proximo");

        await GenerarAsync();

        LeerZip().Values.Should().BeEquivalentTo("urgente", "proximo");
    }

    [Fact]
    public async Task Entre_varias_copias_vigentes_del_mismo_tipo_envia_solo_la_de_emision_mas_reciente_aunque_venza_antes()
    {
        // Decisión del propietario (2026-10-01): cinco reconocimientos vigentes «por algún error»;
        // viaja el de FechaEmision más reciente aunque otro venza mucho más tarde.
        DocumentoDeTrabajador(_ana, _reconocimiento, emision: Hoy.AddDays(-50), vigencia: VigenciaDocumento.VenceEl(Hoy.AddDays(100)), contenido: "v100");
        DocumentoDeTrabajador(_ana, _reconocimiento, emision: Hoy.AddDays(-40), vigencia: VigenciaDocumento.VenceEl(Hoy.AddDays(400)), contenido: "v400-vence-la-ultima");
        DocumentoDeTrabajador(_ana, _reconocimiento, emision: Hoy.AddDays(-10), vigencia: VigenciaDocumento.VenceEl(Hoy.AddDays(20)), contenido: "emision-mas-reciente-vence-antes");
        DocumentoDeTrabajador(_ana, _reconocimiento, emision: Hoy.AddDays(-60), vigencia: VigenciaDocumento.VenceEl(Hoy.AddDays(50)), contenido: "v50");
        DocumentoDeTrabajador(_ana, _reconocimiento, emision: Hoy.AddDays(-70), vigencia: VigenciaDocumento.VenceEl(Hoy.AddDays(60)), contenido: "v60");

        await GenerarAsync();

        LeerZip().Should().ContainSingle().Which.Value.Should().Be("emision-mas-reciente-vence-antes");
    }

    [Fact]
    public async Task La_eleccion_no_depende_del_orden_en_que_devuelve_las_filas_la_base()
    {
        // Mismo titular, tipo, emisión y vencimiento: solo el desempate final (alta, luego Id) decide, y
        // debe dar la misma copia con el conjunto en cualquier orden.
        var copias = Enumerable.Range(0, 4)
            .Select(i => DocumentoDeTrabajador(_ana, _epi, Hoy.AddDays(-5), VigenciaDocumento.VenceEl(Hoy.AddDays(100)), $"copia-{i}"))
            .ToList();

        var elegida = LeerZip((await ConstruirAsync())!.Contenido).Single().Value;

        foreach (var orden in new[] { copias.AsEnumerable().Reverse().ToList(), [copias[2], copias[0], copias[3], copias[1]] })
        {
            _documentos.ListaDocumentos.Clear();
            _documentos.ListaDocumentos.AddRange(orden);

            LeerZip((await ConstruirAsync())!.Contenido).Single().Value
                .Should().Be(elegida, "con el mismo conjunto de copias siempre viaja la misma");
        }
    }

    [Fact]
    public async Task Con_copias_vencidas_y_vigentes_del_mismo_tipo_envia_la_vigente()
    {
        // La vencida está emitida DESPUÉS que la vigente: no puede ganar por «más actual».
        DocumentoDeTrabajador(_ana, _reconocimiento, emision: Hoy.AddDays(-200), vigencia: VigenciaDocumento.VenceEl(Hoy.AddDays(165)), contenido: "vigente-antigua");
        DocumentoDeTrabajador(_ana, _reconocimiento, emision: Hoy.AddDays(-20), vigencia: VigenciaDocumento.VenceEl(Hoy.AddDays(-2)), contenido: "vencida-reciente");

        await GenerarAsync();

        LeerZip().Should().ContainSingle().Which.Value.Should().Be("vigente-antigua");
    }

    [Fact]
    public async Task La_seleccion_es_independiente_por_titular_y_por_ambito()
    {
        // Mismo tipo, dos trabajadores distintos: cada uno conserva el suyo. Y el de la empresa, aparte.
        DocumentoDeTrabajador(_ana, _reconocimiento, Hoy.AddDays(-10), VigenciaDocumento.VenceEl(Hoy.AddDays(100)), "ana-rm");
        DocumentoDeTrabajador(_luis, _reconocimiento, Hoy.AddDays(-10), VigenciaDocumento.VenceEl(Hoy.AddDays(100)), "luis-rm");
        DocumentoDeEmpresa(_seguro, Hoy.AddDays(-10), VigenciaDocumento.VenceEl(Hoy.AddDays(100)), "empresa-seguro");

        await GenerarAsync();

        LeerZip().Values.Should().BeEquivalentTo("ana-rm", "luis-rm", "empresa-seguro");
    }

    [Fact]
    public async Task Un_documento_confirmado_como_que_no_caduca_se_envia()
    {
        DocumentoDeTrabajador(_ana, _formacion, emision: Hoy.AddDays(-900), vigencia: VigenciaDocumento.NoCaduca, contenido: "formacion-60h");
        DocumentoDeTrabajador(_ana, _epi, emision: Hoy.AddDays(-900), vigencia: VigenciaDocumento.VenceEl(Hoy.AddDays(-1)), contenido: "epi-vencido");

        await GenerarAsync();

        LeerZip().Should().ContainSingle().Which.Value.Should().Be("formacion-60h");
    }

    [Fact]
    public async Task No_caduca_confirmado_ya_no_gana_por_vigencia_maxima_a_una_copia_de_emision_mas_reciente()
    {
        // Antes «No caduca» contaba como vigencia máxima y ganaba aunque fuera la más antigua.
        DocumentoDeTrabajador(_ana, _formacion, emision: Hoy.AddDays(-10), vigencia: VigenciaDocumento.VenceEl(Hoy.AddDays(500)), contenido: "con-fecha-reciente");
        DocumentoDeTrabajador(_ana, _formacion, emision: Hoy.AddDays(-900), vigencia: VigenciaDocumento.NoCaduca, contenido: "sin-caducidad-antigua");

        await GenerarAsync();

        LeerZip().Should().ContainSingle().Which.Value.Should().Be("con-fecha-reciente");
    }

    [Fact]
    public async Task No_caduca_confirmado_de_emision_mas_reciente_gana_a_una_copia_con_fecha()
    {
        DocumentoDeTrabajador(_ana, _formacion, emision: Hoy.AddDays(-900), vigencia: VigenciaDocumento.VenceEl(Hoy.AddDays(500)), contenido: "con-fecha-antigua");
        DocumentoDeTrabajador(_ana, _formacion, emision: Hoy.AddDays(-10), vigencia: VigenciaDocumento.NoCaduca, contenido: "sin-caducidad-reciente");

        await GenerarAsync();

        LeerZip().Should().ContainSingle().Which.Value.Should().Be("sin-caducidad-reciente");
    }

    // --- Vigencia sin confirmar (FechaVencimiento sin anotar) ---
    //
    // Si ninguna copia acredita cobertura, sigue viajando la vigente más reciente, con aviso.

    [Fact]
    public async Task La_copia_que_llega_al_ultimo_dia_precede_a_la_reciente_sin_confirmar_y_a_la_que_vence_antes()
    {
        DocumentoDeTrabajador(_ana, _reconocimiento, Hoy.AddDays(-300), VigenciaDocumento.VenceEl(_visita.FechaFin), "cubre");
        DocumentoDeTrabajador(_ana, _reconocimiento, Hoy.AddDays(-2), VigenciaDocumento.VenceEl(_visita.FechaFin.AddDays(-1)), "corta");
        DocumentoDeTrabajador(_ana, _reconocimiento, Hoy.AddDays(-1), VigenciaDocumento.SinConfirmar, "sin-confirmar-reciente");

        await GenerarAsync();

        LeerZip().Should().ContainSingle().Which.Value.Should().Be("cubre");
        _logger.Entradas.Should().NotContain(e => e.Mensaje.Contains("sin vigencia confirmada"));
        (await CrearServicio().LoQueNoViajaraAsync(_visita.Id)).SinCoberturaHastaElFin.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_prevision_y_el_zip_avisan_segun_la_copia_elegida_aunque_haya_que_usar_la_reserva(bool conReserva)
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojDeEnvio(Hoy));
        if (conReserva)
            DocumentoDeTrabajador(_ana, _epi, Hoy.AddDays(-5), VigenciaDocumento.NoCaduca, "no-abre", archivoInexistente: true);
        DocumentoDeTrabajador(_ana, _epi, Hoy.AddDays(-10), VigenciaDocumento.VenceEl(Hoy), "corta");

        var previo = await CrearServicio().LoQueNoViajaraAsync(_visita.Id);
        previo.SinCoberturaHastaElFin.Should().HaveCount(conReserva ? 0 : 1);
        var paquete = (await ConstruirAsync())!;
        LeerZip(paquete.Contenido).Values.Should().Equal("corta");
        paquete.Fuera.SinCoberturaHastaElFin.Should().Equal(new DocumentoFueraDelPaquete(_epi.Nombre, "Ana Garcia"));
    }

    [Fact]
    public async Task La_descarga_directa_avisa_cuando_solo_el_plazo_del_Centro_deja_la_copia_corta()
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojDeEnvio(Hoy));
        _centros.ListaCanalesGestionDocumental.Add(CanalGestionDocumental.PorEmail(_centro.Id, "Acceso", "acceso@example.com", null));
        _tipos.ListaTiposDocumentoCentros.Add(new TipoDocumentoCentro(_epi.Id, _centro.Id, periodicidadEspecialMeses: 12));
        var emision = Hoy.AddYears(-1);
        // En 29 de febrero la suma de doce meses desde el 28 anterior quedaría en ayer.
        if (emision.AddMonths(12) < Hoy) emision = emision.AddDays(1);
        DocumentoDeTrabajador(_ana, _epi, emision, VigenciaDocumento.VenceEl(Hoy.AddDays(90)), "corta");

        var descarga = (await DescargarAsync(new AlcanceDatosServiceFalso(tieneAccesoTotal: true), paraDescargar: true)).Valor;
        var zip = LeerZip(descarga.Contenido);
        zip.Values.Should().Contain("corta");
        zip["LEEME - vigencia de la visita.txt"].Should().Contain("Entrega de EPI - Ana Garcia.pdf");
        descarga.Fuera!.SinCoberturaHastaElFin.Should().ContainSingle();
    }

    [Fact]
    public async Task Una_copia_sin_vigencia_confirmada_de_emision_mas_antigua_pierde_frente_a_una_confirmada()
    {
        DocumentoDeTrabajador(_ana, _reconocimiento, Hoy.AddDays(-300), VigenciaDocumento.SinConfirmar, "sin-confirmar-antigua");
        DocumentoDeTrabajador(_ana, _reconocimiento, Hoy.AddDays(-20), VigenciaDocumento.VenceEl(Hoy.AddDays(65)), "vigencia-comprobada-reciente");

        await GenerarAsync();

        LeerZip().Should().ContainSingle().Which.Value.Should().Be("vigencia-comprobada-reciente");
        _logger.Entradas.Should().NotContain(e => e.Mensaje.Contains("sin vigencia confirmada"),
            "se envió una copia confirmada: no hay nada sin confirmar que avisar");
    }

    [Fact]
    public async Task A_igual_emision_una_copia_confirmada_precede_a_una_sin_confirmar()
    {
        // La confirmada se siembra PRIMERO: sin el paso «confirmada antes», el desempate por alta (la
        // más tardía gana) daría la sin confirmar, así que el test no puede pasar por casualidad.
        DocumentoDeTrabajador(_ana, _formacion, Hoy.AddDays(-30), VigenciaDocumento.NoCaduca, "no-caduca");
        DocumentoDeTrabajador(_ana, _formacion, Hoy.AddDays(-30), VigenciaDocumento.SinConfirmar, "sin-confirmar");

        await GenerarAsync();

        LeerZip().Should().ContainSingle().Which.Value.Should().Be("no-caduca");
    }

    [Fact]
    public async Task Si_solo_hay_copias_sin_confirmar_se_envia_la_mas_reciente_y_queda_registrado()
    {
        DocumentoDeTrabajador(_ana, _reconocimiento, Hoy.AddDays(-200), VigenciaDocumento.SinConfirmar, "sin-confirmar-antigua");
        DocumentoDeTrabajador(_ana, _reconocimiento, Hoy.AddDays(-20), VigenciaDocumento.SinConfirmar, "sin-confirmar-reciente");

        await GenerarAsync();

        LeerZip().Should().ContainSingle().Which.Value.Should().Be("sin-confirmar-reciente");
        _logger.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning
                && e.Mensaje.Contains("sin vigencia confirmada") && e.Mensaje.Contains(_reconocimiento.Id.ToString()),
            "lo que viaja sin vigencia confirmada tiene que constar, con su tipo");
        _logger.Entradas.Should().NotContain(e => e.Mensaje.Contains("Ana") || e.Mensaje.Contains("Garcia"),
            "el log lleva identificadores, no el nombre del trabajador");
    }

    [Fact]
    public async Task Frente_a_una_copia_vencida_se_envia_la_sin_confirmar()
    {
        // Sin confirmar no es vencido: no se sabe que no sirva. La vencida es más reciente y aun así no viaja.
        DocumentoDeTrabajador(_ana, _reconocimiento, Hoy.AddDays(-400), VigenciaDocumento.SinConfirmar, "sin-confirmar");
        DocumentoDeTrabajador(_ana, _reconocimiento, Hoy.AddDays(-10), VigenciaDocumento.VenceEl(Hoy.AddDays(-2)), "vencida-reciente");

        await GenerarAsync();

        LeerZip().Should().ContainSingle().Which.Value.Should().Be("sin-confirmar");
    }

    [Fact]
    public async Task Un_tipo_con_solo_copias_vencidas_no_se_envia_y_queda_registrado()
    {
        DocumentoDeTrabajador(_ana, _reconocimiento, emision: Hoy.AddDays(-500), vigencia: VigenciaDocumento.VenceEl(Hoy.AddDays(-30)), contenido: "vencido-1");
        DocumentoDeTrabajador(_ana, _reconocimiento, emision: Hoy.AddDays(-700), vigencia: VigenciaDocumento.VenceEl(Hoy.AddDays(-200)), contenido: "vencido-2");
        DocumentoDeTrabajador(_ana, _epi, emision: Hoy.AddDays(-10), vigencia: VigenciaDocumento.VenceEl(Hoy.AddDays(100)), contenido: "epi-vigente");

        await GenerarAsync();

        LeerZip().Should().ContainSingle().Which.Value.Should().Be("epi-vigente");
        _logger.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning && e.Mensaje.Contains(_reconocimiento.Id.ToString()),
            "el tipo omitido por vencido tiene que constar, con su identificador, para que nadie lo eche en falta a ciegas");
        _logger.Entradas.Should().NotContain(e => e.Mensaje.Contains("Ana") || e.Mensaje.Contains("Garcia"),
            "el log lleva identificadores, no el nombre del trabajador");
    }

    [Fact]
    public async Task Si_todo_esta_vencido_no_se_genera_paquete_ni_mensaje()
    {
        DocumentoDeTrabajador(_ana, _reconocimiento, emision: Hoy.AddDays(-500), vigencia: VigenciaDocumento.VenceEl(Hoy.AddDays(-30)), contenido: "vencido");
        DocumentoDeEmpresa(_seguro, emision: Hoy.AddDays(-500), vigencia: VigenciaDocumento.VenceEl(Hoy.AddDays(-1)), contenido: "seguro-vencido");

        await GenerarAsync();

        _conversacion.Mensajes.Should().BeEmpty("un zip sin nada vigente no se manda al cliente");
        _almacenamiento.ArchivosGuardados.Should().Be(2, "solo los dos originales sembrados; no se guardó ningún zip");
        _logger.Entradas.Should().Contain(e => e.Nivel == LogLevel.Warning);
    }

    /// <summary>«Cómo se entra aquí» descarta por este dominio lo que no salió de TALVEG (<c>RemitentesSinEnvioReal</c>).</summary>
    [Fact]
    public async Task El_mensaje_del_paquete_lleva_un_remitente_del_dominio_reservado()
    {
        DocumentoDeEmpresa(_seguro, Hoy.AddDays(-10), VigenciaDocumento.VenceEl(Hoy.AddDays(100)), "seguro");

        await GenerarAsync();

        _conversacion.Mensajes.Should().ContainSingle().Which.Remitente.Should().EndWith("@sistema.local");
    }

    [Fact]
    public async Task El_zip_interno_deja_el_ultimo_entrante_pendiente_de_respuesta()
    {
        var pregunta = _conversacion.AgregarMensaje(DireccionMensaje.Entrante, _conversacion.Canal,
            "acceso@example.test", "¿Está todo?", DateTime.UtcNow.AddMinutes(-5));
        DocumentoDeEmpresa(_seguro, Hoy.AddDays(-10), VigenciaDocumento.NoCaduca, "seguro");

        await GenerarAsync();

        _conversacion.Mensajes.Should().HaveCount(2);
        _conversacion.Mensajes.Single(m => m.Direccion == DireccionMensaje.Saliente).EsAutomatico.Should().BeTrue();
        _conversacion.Mensajes.Where(m => !m.EsAutomatico).Should().ContainSingle().Which.Should().BeSameAs(pregunta);
    }

    private sealed class RelojDeEnvio(DateOnly dia) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(dia.ToDateTime(new TimeOnly(12, 0), DateTimeKind.Utc));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_mismo_zip_con_aviso_de_cobertura_solo_sale_si_ya_se_mostro(bool visto)
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojDeEnvio(Hoy));
        _centros.ListaCanalesGestionDocumental.Add(CanalGestionDocumental.PorEmail(_centro.Id, "Acceso", "acceso@example.com", null));
        var emision = Hoy.AddYears(-1);
        if (emision.AddMonths(12) < Hoy) emision = emision.AddDays(1);
        DocumentoDeTrabajador(_ana, _epi, emision, VigenciaDocumento.VenceEl(Hoy.AddDays(90)), "corta");
        var acceso = new AlcanceDatosServiceFalso(tieneAccesoTotal: true);
        var preparado = (await DescargarAsync(acceso)).Valor;
        preparado.Fuera!.SinCoberturaHastaElFin.Should().BeEmpty();
        _tipos.ListaTiposDocumentoCentros.Add(new TipoDocumentoCentro(_epi.Id, _centro.Id, periodicidadEspecialMeses: 12));
        var actual = (await DescargarAsync(acceso)).Valor;
        actual.Fuera!.SinCoberturaHastaElFin.Should().ContainSingle();
        LeerZip(actual.Contenido).Should().BeEquivalentTo(LeerZip(preparado.Contenido));
        var emisor = new MediatorFalso
        {
            Despachar = peticion => peticion switch
            {
                ObtenerPaqueteDocumentalVisitaQuery consulta => DescargarAsync(acceso, consulta: consulta),
                EnviarMensajeNuevoCommand => Task.FromResult(Result.Exito(Guid.NewGuid())),
                _ => throw new NotSupportedException()
            }
        };

        var resultado = await EnviarAsync(emisor, Guid.NewGuid(), visto ? actual : preparado);
        resultado.EsExitoso.Should().Be(visto);
        emisor.Enviados.OfType<EnviarMensajeNuevoCommand>().Should().HaveCount(visto ? 1 : 0);
        _visita.DocumentacionGestionada.Should().Be(visto);
        if (!visto) resultado.Error.Codigo.Should().Be("Visita.PaqueteCambiado");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Al_cambiar_de_dia_se_revalida_el_zip_y_solo_se_envia_si_sigue_igual(bool caduca)
    {
        using var preparacion = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojDeEnvio(Hoy));
        _centros.ListaCanalesGestionDocumental.Add(CanalGestionDocumental.PorEmail(_centro.Id, "Acceso", "acceso@example.com", null));
        DocumentoDeEmpresa(_seguro, Hoy.AddDays(-10), VigenciaDocumento.NoCaduca, "seguro");
        DocumentoDeTrabajador(_ana, _epi, Hoy.AddDays(-10), VigenciaDocumento.VenceEl(Hoy.AddDays(caduca ? 1 : 100)), "epi");
        var acceso = new AlcanceDatosServiceFalso(tieneAccesoTotal: true);
        var paquete = (await DescargarAsync(acceso)).Valor;
        LeerZip(paquete.Contenido).Should().HaveCount(2);
        var emisor = new MediatorFalso
        {
            Despachar = peticion => peticion switch
            {
                ObtenerPaqueteDocumentalVisitaQuery consulta => DescargarAsync(acceso, consulta: consulta),
                EnviarMensajeNuevoCommand => Task.FromResult(Result.Exito(Guid.NewGuid())),
                _ => throw new NotSupportedException()
            }
        };

        using var envio = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojDeEnvio(Hoy.AddDays(2)));
        var resultado = await EnviarAsync(emisor, Guid.NewGuid(), paquete);

        emisor.Enviados.OfType<ObtenerPaqueteDocumentalVisitaQuery>().Should().ContainSingle();
        emisor.Enviados.OfType<EnviarMensajeNuevoCommand>().Should().HaveCount(caduca ? 0 : 1);
        resultado.EsExitoso.Should().Be(!caduca);
        _visita.DocumentacionGestionada.Should().Be(!caduca);
        if (caduca) resultado.Error.Codigo.Should().Be("Visita.PaqueteCambiado");
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public async Task Solo_compite_la_copia_obligada_a_firma_si_el_pdf_coincide_con_el_acto_en_campo(
        bool hayFirma, bool coincide, bool viaja)
    {
        DocumentoDeTrabajador(_ana, _epi, Hoy.AddDays(-20), VigenciaDocumento.NoCaduca, "reserva");
        var generado = DocumentoDeTrabajador(_ana, _epi, Hoy, VigenciaDocumento.NoCaduca, "generado");
        GeneradoPara(_centro, generado, _plantillas.ConFirmaObligatoria());
        if (hayFirma)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(coincide ? "generado" : "otro");
            _documentos.ListaFirmasEnCampoDocumento.Add(new FirmaEnCampoDocumento(
                generado.Id, Guid.NewGuid(), "Ana", "Usuario", DateTime.UtcNow, null,
                Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes))));
        }

        await GenerarAsync();
        LeerZip().Values.Should().Equal(viaja ? "generado" : "reserva");
        (await ConstruirAsync())!.Documentos.Select(d => d.DocumentoId).Contains(generado.Id).Should().Be(viaja);
    }

    [Fact]
    public async Task Rechazar_dos_veces_el_zip_anterior_no_registra_aperturas_de_la_copia_nueva()
    {
        _centros.ListaCanalesGestionDocumental.Add(CanalGestionDocumental.PorEmail(_centro.Id, "Acceso", "acceso@example.com", null));
        var anterior = DocumentoDeTrabajador(_ana, _epi, Hoy.AddDays(-1), VigenciaDocumento.NoCaduca, "anterior");
        var acceso = new AlcanceDatosServiceFalso(tieneAccesoTotal: true);
        var preparado = (await DescargarAsync(acceso)).Valor;
        _registro.Registrados.Should().Equal((anterior.Id, TipoAccesoDocumentoSensible.Apertura));
        var nueva = DocumentoDeTrabajador(_ana, _epi, Hoy, VigenciaDocumento.NoCaduca, "nueva");
        var emisor = new MediatorFalso
        {
            Despachar = peticion => peticion switch
            {
                ObtenerPaqueteDocumentalVisitaQuery consulta => DescargarAsync(acceso, consulta: consulta),
                EnviarMensajeNuevoCommand => Task.FromResult(Result.Exito(Guid.NewGuid())),
                _ => throw new NotSupportedException()
            }
        };

        for (var intento = 0; intento < 2; intento++)
        {
            var resultado = await EnviarAsync(emisor, Guid.NewGuid(), preparado);
            resultado.Error.Codigo.Should().Be("Visita.PaqueteCambiado");
        }
        emisor.Enviados.OfType<EnviarMensajeNuevoCommand>().Should().BeEmpty();
        _registro.Registrados.Should().Equal((anterior.Id, TipoAccesoDocumentoSensible.Apertura));
        _registro.Senales.Should().Equal(anterior.Id);

        var revisado = (await DescargarAsync(acceso)).Valor;
        (await EnviarAsync(emisor, Guid.NewGuid(), revisado)).EsExitoso.Should().BeTrue();
        _registro.Registrados.Should().Equal((anterior.Id, TipoAccesoDocumentoSensible.Apertura),
            (nueva.Id, TipoAccesoDocumentoSensible.Apertura), (nueva.Id, TipoAccesoDocumentoSensible.Apertura));
        _registro.Senales.Should().Equal(anterior.Id, nueva.Id, nueva.Id);
    }

    [Fact]
    public async Task El_correo_revalida_incluso_el_mismo_dia_y_no_reenvia_el_zip_anterior_a_la_firma_pendiente()
    {
        _centros.ListaCanalesGestionDocumental.Add(CanalGestionDocumental.PorEmail(_centro.Id, "Acceso", "acceso@example.com", null));
        DocumentoDeEmpresa(_seguro, Hoy, VigenciaDocumento.NoCaduca, "seguro");
        var documento = DocumentoDeTrabajador(_ana, _epi, Hoy, VigenciaDocumento.NoCaduca, "no-debe-salir");
        var acceso = new AlcanceDatosServiceFalso(tieneAccesoTotal: true);
        var paquete = (await DescargarAsync(acceso)).Valor;
        GeneradoPara(_centro, documento, _plantillas.ConFirmaObligatoria());
        var emisor = new MediatorFalso
        {
            Despachar = peticion => peticion switch
            {
                ObtenerPaqueteDocumentalVisitaQuery consulta => DescargarAsync(acceso, consulta: consulta),
                EnviarMensajeNuevoCommand => Task.FromResult(Result.Exito(Guid.NewGuid())),
                _ => throw new NotSupportedException()
            }
        };
        var resultado = await EnviarAsync(emisor, Guid.NewGuid(), paquete);
        resultado.Error.Codigo.Should().Be("Visita.PaqueteCambiado");
        emisor.Enviados.OfType<EnviarMensajeNuevoCommand>().Should().BeEmpty();
        _visita.DocumentacionGestionada.Should().BeFalse();
    }

    [Fact]
    public async Task El_buzon_preseleccionado_no_decide_el_Cliente_empresarial_del_hilo()
    {
        var buzon = Guid.NewGuid();
        _centros.ListaCanalesGestionDocumental.Add(CanalGestionDocumental.PorEmail(_centro.Id, "Acceso", "acceso@example.com", null));
        SembrarDocumento();
        var acceso = new AlcanceDatosServiceFalso(tieneAccesoTotal: true);
        var paquete = (await DescargarAsync(acceso)).Valor;
        var emisor = new MediatorFalso
        {
            Despachar = peticion => peticion switch
            {
                ObtenerPaqueteDocumentalVisitaQuery consulta => DescargarAsync(acceso, consulta: consulta),
                EnviarMensajeNuevoCommand => Task.FromResult(Result.Exito(Guid.NewGuid())),
                _ => throw new NotSupportedException()
            }
        };

        (await EnviarAsync(emisor, buzon, paquete)).EsExitoso.Should().BeTrue();

        var correo = emisor.Enviados.OfType<EnviarMensajeNuevoCommand>().Should().ContainSingle().Subject;
        correo.ConexionIntegracionId.Should().Be(buzon);
        correo.ClienteId.Should().Be(_centro.ClienteId);
    }

    [Fact]
    public async Task Si_Graph_no_confirma_el_paquete_la_Visita_sigue_pendiente_y_no_se_reenvia()
    {
        _centros.ListaCanalesGestionDocumental.Add(CanalGestionDocumental.PorEmail(_centro.Id, "Acceso", "acceso@example.com", null));
        SembrarDocumento();
        var acceso = new AlcanceDatosServiceFalso(tieneAccesoTotal: true);
        var paquete = (await DescargarAsync(acceso)).Valor;
        var conexion = new ConexionIntegracion("cae@empresa.test", "Buzón CAE").Verificada();
        var registro = new RegistroExportacionFalso();
        var (correo, conversaciones, graph) = new EnviarMensajeNuevoCommandHandlerTests().CrearHandler(
            conexion, registroSalida: registro);
        graph.Incierto = true;
        var emisor = new MediatorFalso
        {
            Despachar = peticion => peticion switch
            {
                ObtenerPaqueteDocumentalVisitaQuery consulta => DescargarAsync(acceso, consulta: consulta),
                EnviarMensajeNuevoCommand mensaje => correo.Handle(mensaje, CancellationToken.None),
                _ => throw new NotSupportedException()
            }
        };

        var resultado = await EnviarAsync(emisor, conexion.Id, paquete);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Should().Be(EnvioIncierto.Correo);
        graph.VecesEnviado.Should().Be(1);
        registro.Filas.Should().ContainSingle().Which.Criterios.Should().Contain("origen", "PaqueteAcreditacion");
        registro.Aceptaciones.Should().BeEmpty("el paquete no es una prioridad ni una reclamación");
        conversaciones.Conversaciones.Should().BeEmpty();
        _visita.DocumentacionGestionada.Should().BeFalse();
    }

    private sealed class RegistroDecisiones : IRegistroAccesoDatoSensibleRepository
    {
        public List<RegistroAuditoria> Filas { get; } = [];
        public Action? AlGuardar { get; set; }

        public Task GuardarAsync(RegistroAuditoria registro, CancellationToken cancellationToken = default)
        {
            Filas.Add(registro);
            AlGuardar?.Invoke();
            return Task.CompletedTask;
        }
    }

    private readonly RegistroDecisiones _decisiones = new();
    private readonly Guid _real = Guid.NewGuid();
    private readonly Guid _simulado = Guid.NewGuid();

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public async Task Cancelar_al_confirmar_firmas_o_con_el_borrador_creado_impide_enviar(bool alConfirmar, int borradores)
    {
        _centros.ListaCanalesGestionDocumental.Add(CanalGestionDocumental.PorEmail(_centro.Id, "Acceso", "acceso@example.com", null));
        var generado = DocumentoDeTrabajador(_ana, _epi, Hoy, VigenciaDocumento.NoCaduca, "generado");
        GeneradoPara(_centro, generado, _plantillas.ConFirmaObligatoria(RolFirmantePlantilla.Otro));
        _documentos.ListaFirmasEnCampoDocumento.Add(new FirmaEnCampoDocumento(
            generado.Id, Guid.NewGuid(), "Ana", "Usuario", DateTime.UtcNow, null,
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("generado"u8))));
        var acceso = new AlcanceDatosServiceFalso(tieneAccesoTotal: true);
        var preparado = (await DescargarAsync(acceso)).Valor;
        var conexion = new ConexionIntegracion("cae@empresa.test", "Buzón CAE").Verificada();
        void Cancelar() => _visita.Cancelar(DateTime.UtcNow, null);
        if (alConfirmar) _decisiones.AlGuardar = Cancelar;
        var (correo, conversaciones, graph) = new EnviarMensajeNuevoCommandHandlerTests().CrearHandler(
            conexion, configurarRepositorio: r => r.AlLeerAncla = lectura =>
            {
                if (!alConfirmar && lectura == 2) Cancelar();
            });
        var emisor = new MediatorFalso
        {
            Despachar = peticion => peticion switch
            {
                ObtenerPaqueteDocumentalVisitaQuery consulta => DescargarAsync(acceso, consulta: consulta),
                EnviarMensajeNuevoCommand mensaje => correo.Handle(mensaje, CancellationToken.None),
                _ => throw new NotSupportedException()
            }
        };

        var resultado = await EnviarAsync(emisor, conexion.Id, preparado, preparado.Revision!.Referencia);

        resultado.Error.Codigo.Should().Be("Visita.Cancelada");
        _decisiones.Filas.Should().ContainSingle();
        graph.BorradoresCreados.Should().Be(borradores);
        graph.BorradoresNoEnviados.Should().Be(borradores);
        graph.VecesEnviado.Should().Be(0);
        conversaciones.Conversaciones.Should().BeEmpty();
        _visita.DocumentacionGestionada.Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancelar_al_emitir_las_senales_impide_entregar_el_zip_o_preparar_el_correo(bool paraDescargar)
    {
        _centros.ListaCanalesGestionDocumental.Add(CanalGestionDocumental.PorEmail(_centro.Id, "Acceso", "acceso@example.com", null));
        SembrarDocumento();
        _registro.AlEmitir = () => _visita.Cancelar(DateTime.UtcNow, null);

        var resultado = await DescargarAsync(new AlcanceDatosServiceFalso(tieneAccesoTotal: true), paraDescargar);

        _registro.Senales.Should().ContainSingle();
        resultado.Error.Codigo.Should().Be("Visita.Cancelada");
    }

    [Fact]
    public async Task La_descarga_de_visita_solo_cuenta_la_apertura_confirmada()
    {
        _centros.ListaCanalesGestionDocumental.Add(CanalGestionDocumental.PorEmail(_centro.Id, "Acceso", "acceso@example.com", null));
        var generado = DocumentoDeTrabajador(_ana, _epi, Hoy, VigenciaDocumento.NoCaduca, "generado");
        GeneradoPara(_centro, generado, _plantillas.ConFirmaObligatoria(RolFirmantePlantilla.Otro));
        _documentos.ListaFirmasEnCampoDocumento.Add(new FirmaEnCampoDocumento(
            generado.Id, Guid.NewGuid(), "Ana", "Usuario", DateTime.UtcNow, null,
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("generado"u8))));
        var handler = new ObtenerPaqueteDocumentalVisitaQueryHandler(
            _visitas, _centros, new AlcanceDatosServiceFalso(tieneAccesoTotal: true), CrearServicio(),
            new CurrentUserServiceFalso(Guid.NewGuid(), "GestorCae"), new SesionPrivilegiadaAusente());
        string? mostrada = null;
        var consulta = new ObtenerPaqueteDocumentalVisitaQuery(_visita.Id, ParaDescargar: true)
        {
            ConfirmarFirmasAsync = revision =>
            {
                mostrada = revision.Referencia;
                return Task.FromResult(false);
            }
        };
        (await handler.Handle(consulta, CancellationToken.None)).EsFallido.Should().BeTrue();
        mostrada.Should().NotBeNullOrEmpty();
        _registro.Registrados.Should().BeEmpty();

        var entrega = await handler.Handle(consulta with
        {
            ConfirmarFirmasAsync = revision => Task.FromResult(revision.Referencia == mostrada)
        }, CancellationToken.None);
        LeerZip(entrega.Valor.Contenido).Values.Should().Contain("generado");
        _registro.Registrados.Should().Equal((generado.Id, TipoAccesoDocumentoSensible.Apertura));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_firma_dudosa_impide_el_adjunto_automatico_y_exige_confirmar_el_correo(bool aceptar)
    {
        _centros.ListaCanalesGestionDocumental.Add(CanalGestionDocumental.PorEmail(_centro.Id, "Acceso", "acceso@example.com", null));
        var generado = DocumentoDeTrabajador(_ana, _epi, Hoy, VigenciaDocumento.NoCaduca, "generado");
        GeneradoPara(_centro, generado, _plantillas.ConFirmaObligatoria(RolFirmantePlantilla.Otro));
        _documentos.ListaFirmasEnCampoDocumento.Add(new FirmaEnCampoDocumento(
            generado.Id, Guid.NewGuid(), "Ana", "Usuario", DateTime.UtcNow, null,
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("generado"u8))));

        await GenerarAsync();
        _conversacion.Mensajes.Should().BeEmpty();
        _logger.Entradas.Should().Contain(e => e.Mensaje.Contains("confirmar las firmas"));
        _registro.Registrados.Should().BeEmpty();

        var acceso = new AlcanceDatosServiceFalso(tieneAccesoTotal: true);
        var paquete = (await DescargarAsync(acceso)).Valor;
        paquete.Revision!.Mensaje.Should().Contain("rol");
        (await DescargarAsync(acceso, paraDescargar: true)).Valor.Revision!.Referencia.Should().Be(paquete.Revision.Referencia);
        var emisor = new MediatorFalso
        {
            Despachar = peticion => peticion switch
            {
                ObtenerPaqueteDocumentalVisitaQuery consulta => DescargarAsync(acceso, consulta: consulta),
                EnviarMensajeNuevoCommand => Task.FromResult(Result.Exito(Guid.NewGuid())),
                _ => throw new NotSupportedException()
            }
        };
        var resultado = await EnviarAsync(emisor, Guid.NewGuid(), paquete, aceptar ? paquete.Revision.Referencia : "otra");
        _registro.Registrados.Should().HaveCount(aceptar ? 3 : 2);
        resultado.EsExitoso.Should().Be(aceptar);
        emisor.Enviados.OfType<EnviarMensajeNuevoCommand>().Should().HaveCount(aceptar ? 1 : 0);
        _visita.DocumentacionGestionada.Should().Be(aceptar);
        if (!aceptar)
        {
            resultado.Error.Codigo.Should().Be("Visita.RevisarFirmas");
            _decisiones.Filas.Should().BeEmpty();
            return;
        }

        var decision = _decisiones.Filas.Should().ContainSingle().Subject;
        decision.Accion.Should().Be(RegistroAuditoria.AccionSalidaConfirmada);
        decision.EntidadId.Should().Be(generado.Id);
        decision.ActorRealUsuarioId.Should().Be(_real);
        decision.UsuarioId.Should().Be(_simulado);
        decision.DatosDespues.Should().Contain("rol").And.NotContain("Ana");
    }

    private Task<Result<Guid>> EnviarAsync(MediatorFalso emisor, Guid buzon, PaqueteDocumentalDescargaDto paquete, string? firmas = null)
    {
        var visitas = new VisitaRepositorioFalso();
        visitas.Agregar(_visita);
        var handler = new EnviarPaqueteAcreditacionVisitaCommandHandler(visitas, _centros,
            new AlcanceDatosServiceFalso(tieneAccesoTotal: true), emisor, _unitOfWork,
            new RegistroQueCapturaTodo<EnviarPaqueteAcreditacionVisitaCommandHandler>(), _descarte,
            new RegistroConfirmacionFirma(new ActorAuditoriaFijoFalso(
                new ActorAuditoria(_real, _simulado, TipoViaAcceso.SesionPrivilegiada, Guid.NewGuid())), _decisiones),
            new TransaccionDeComandoFalsa(), _registro);
        return handler.Handle(new EnviarPaqueteAcreditacionVisitaCommand(
            _visita.Id, _visita.Version, buzon, ["acceso@example.test"], "Acceso", "<p>Documentación</p>",
            [new(paquete.NombreArchivo, "application/zip", paquete.Contenido)])
        {
            DiaPreparacion = paquete.DiaPreparacion,
            FirmasConfirmadas = firmas,
            AvisosMostrados = paquete.Fuera
        },
            CancellationToken.None);
    }

    [Fact]
    public async Task El_correo_anuncia_los_documentos_enviados_no_los_existentes()
    {
        DocumentoDeTrabajador(_ana, _reconocimiento, Hoy.AddDays(-50), VigenciaDocumento.VenceEl(Hoy.AddDays(100)), "a");
        DocumentoDeTrabajador(_ana, _reconocimiento, Hoy.AddDays(-40), VigenciaDocumento.VenceEl(Hoy.AddDays(200)), "b");
        DocumentoDeTrabajador(_ana, _epi, Hoy.AddDays(-500), VigenciaDocumento.VenceEl(Hoy.AddDays(-5)), "vencido");
        DocumentoDeEmpresa(_seguro, Hoy.AddDays(-10), VigenciaDocumento.VenceEl(Hoy.AddDays(100)), "seguro");

        await GenerarAsync();

        _conversacion.Mensajes.Should().ContainSingle().Which.CuerpoHtml.Should().Contain("(2 documento(s))");
    }

    [Fact]
    public async Task Si_el_archivo_de_la_mejor_copia_no_se_puede_abrir_envia_la_siguiente_vigente()
    {
        // Storage inconsistente: la de emisión más reciente apunta a un objeto que ya no existe, y la reserva
        // sigue el mismo orden (emisión), no el de vigencia: la de -90 vence mucho más tarde y NO es la elegida.
        DocumentoDeTrabajador(_ana, _reconocimiento, Hoy.AddDays(-10), VigenciaDocumento.VenceEl(Hoy.AddDays(100)), "irrelevante", archivoInexistente: true);
        DocumentoDeTrabajador(_ana, _reconocimiento, Hoy.AddDays(-30), VigenciaDocumento.VenceEl(Hoy.AddDays(200)), "copia-de-reserva");
        DocumentoDeTrabajador(_ana, _reconocimiento, Hoy.AddDays(-90), VigenciaDocumento.VenceEl(Hoy.AddDays(900)), "otra-copia");

        await GenerarAsync();

        LeerZip().Should().ContainSingle("sigue siendo uno por titular y tipo").Which.Value.Should().Be("copia-de-reserva");
    }

    [Fact]
    public async Task El_aviso_de_copia_ilegible_identifica_el_documento_sin_revelar_la_clave()
    {
        var ilegible = DocumentoDeTrabajador(_ana, _reconocimiento, Hoy.AddDays(-10),
            VigenciaDocumento.VenceEl(Hoy.AddDays(100)), "irrelevante", archivoInexistente: true);
        DocumentoDeTrabajador(_ana, _reconocimiento, Hoy.AddDays(-30),
            VigenciaDocumento.VenceEl(Hoy.AddDays(200)), "reserva");

        var paquete = await ConstruirAsync();

        LeerZip(paquete!.Contenido).Should().ContainSingle().Which.Value.Should().Be("reserva");
        var aviso = _logger.Entradas.Where(e => e.Mensaje.Contains("No se pudo abrir")).Should().ContainSingle().Subject;
        aviso.Nivel.Should().Be(LogLevel.Warning);
        aviso.Mensaje.Should().Contain(ilegible.Id.ToString()).And.NotContain(ilegible.ArchivoUrl!);
    }

    /// <summary>
    /// S-C-3 (OWASP API4:2023): sin hueco en el presupuesto de memoria no se prueba la copia siguiente ni se
    /// salta el documento, porque eso daría por completo un paquete al que le faltan; el paquete entero falla.
    /// </summary>
    [Fact]
    public async Task Sin_hueco_en_el_presupuesto_de_memoria_el_paquete_falla_entero_en_vez_de_saltarse_documentos()
    {
        DocumentoDeTrabajador(_ana, _reconocimiento, Hoy.AddDays(-10), VigenciaDocumento.VenceEl(Hoy.AddDays(100)), "elegida");
        DocumentoDeTrabajador(_ana, _reconocimiento, Hoy.AddDays(-30), VigenciaDocumento.VenceEl(Hoy.AddDays(200)), "reserva");
        _almacenamiento.ExcepcionAlAbrir = new PresupuestoMemoriaAgotadoException();

        var construir = ConstruirAsync;

        await construir.Should().ThrowExactlyAsync<PresupuestoMemoriaAgotadoException>();
        _logger.Entradas.Should().NotContain(e => e.Mensaje.Contains("No se pudo abrir"));
    }

    [Fact]
    public async Task El_aviso_de_sin_confirmar_refleja_lo_que_viajo_si_la_elegida_no_se_pudo_abrir()
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojDeEnvio(Hoy));
        // Ninguna acredita cobertura hasta el fin. La más reciente no se abre y viaja la confirmada.
        DocumentoDeTrabajador(_ana, _reconocimiento, Hoy.AddDays(-5), VigenciaDocumento.SinConfirmar, "irrelevante", archivoInexistente: true);
        DocumentoDeTrabajador(_ana, _reconocimiento, Hoy.AddDays(-50), VigenciaDocumento.VenceEl(Hoy), "confirmada-de-reserva");

        await GenerarAsync();

        LeerZip().Should().ContainSingle().Which.Value.Should().Be("confirmada-de-reserva");
        _logger.Entradas.Should().Contain(e => e.Mensaje.Contains("No se pudo abrir"));
        _logger.Entradas.Should().NotContain(e => e.Mensaje.Contains("sin vigencia confirmada"));
    }

    [Fact]
    public async Task El_aviso_de_sin_confirmar_consta_si_la_copia_de_reserva_que_viaja_esta_sin_confirmar()
    {
        DocumentoDeTrabajador(_ana, _reconocimiento, Hoy.AddDays(-5), VigenciaDocumento.VenceEl(Hoy.AddDays(100)), "irrelevante", archivoInexistente: true);
        DocumentoDeTrabajador(_ana, _reconocimiento, Hoy.AddDays(-50), VigenciaDocumento.SinConfirmar, "sin-confirmar-de-reserva");

        await GenerarAsync();

        LeerZip().Should().ContainSingle().Which.Value.Should().Be("sin-confirmar-de-reserva");
        _logger.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning
            && e.Mensaje.Contains("sin vigencia confirmada") && e.Mensaje.Contains(_reconocimiento.Id.ToString()));
    }

    [Fact]
    public async Task La_copia_de_reserva_nunca_es_una_vencida()
    {
        DocumentoDeTrabajador(_ana, _reconocimiento, Hoy.AddDays(-10), VigenciaDocumento.VenceEl(Hoy.AddDays(400)), "irrelevante", archivoInexistente: true);
        DocumentoDeTrabajador(_ana, _reconocimiento, Hoy.AddDays(-500), VigenciaDocumento.VenceEl(Hoy.AddDays(-3)), "vencida-legible");
        DocumentoDeTrabajador(_ana, _epi, Hoy.AddDays(-10), VigenciaDocumento.VenceEl(Hoy.AddDays(100)), "epi-vigente");

        await GenerarAsync();

        LeerZip().Should().ContainSingle().Which.Value.Should().Be("epi-vigente");
    }

    [Fact]
    public async Task El_correo_cuenta_lo_adjuntado_aunque_un_archivo_no_se_pueda_abrir()
    {
        DocumentoDeTrabajador(_ana, _reconocimiento, Hoy.AddDays(-10), VigenciaDocumento.VenceEl(Hoy.AddDays(400)), "irrelevante", archivoInexistente: true);
        DocumentoDeTrabajador(_ana, _epi, Hoy.AddDays(-10), VigenciaDocumento.VenceEl(Hoy.AddDays(100)), "epi");
        DocumentoDeEmpresa(_seguro, Hoy.AddDays(-10), VigenciaDocumento.VenceEl(Hoy.AddDays(100)), "seguro");

        await GenerarAsync();

        _conversacion.Mensajes.Should().ContainSingle().Which.CuerpoHtml.Should().Contain("(2 documento(s))");
    }

    [Fact]
    public async Task Un_centro_sin_gestion_cae_no_recibe_paquete_aunque_haya_documentos_vigentes()
    {
        DocumentoDeTrabajador(_ana, _epi, Hoy.AddDays(-10), VigenciaDocumento.VenceEl(Hoy.AddDays(100)), "epi-vigente");
        _centro.EstablecerGestionCae(ModalidadGestionCae.SinGestionCae);

        await GenerarAsync();

        _conversacion.Mensajes.Should().BeEmpty("un Centro sin gestión CAE no pide acreditación (P1-X2)");
    }

    // P1-X1: la descarga manual (Centro gestionado por correo) usa ConstruirAsync. Misma
    // selección que el adjunto al buzón, sin tocar ninguna conversación.

    [Fact]
    public async Task Construir_aplica_la_misma_seleccion_sin_adjuntar_a_ninguna_conversacion()
    {
        DocumentoDeTrabajador(_ana, _reconocimiento, Hoy.AddDays(-400), VigenciaDocumento.VenceEl(Hoy.AddDays(-1)), "vencido");
        DocumentoDeTrabajador(_ana, _epi, Hoy.AddDays(-200), VigenciaDocumento.VenceEl(Hoy.AddDays(100)), "epi-antiguo");
        DocumentoDeTrabajador(_ana, _epi, Hoy.AddDays(-10), VigenciaDocumento.VenceEl(Hoy.AddDays(300)), "epi-reciente");
        DocumentoDeEmpresa(_seguro, Hoy.AddDays(-10), VigenciaDocumento.VenceEl(Hoy.AddDays(100)), "seguro");

        var paquete = await ConstruirAsync();

        paquete.Should().NotBeNull();
        LeerZip(paquete!.Contenido).Values.Should().BeEquivalentTo("epi-reciente", "seguro");
        _conversacion.Mensajes.Should().BeEmpty("la descarga manual no pasa por el buzón (D-1)");
    }

    [Fact]
    public async Task Construir_devuelve_solo_los_documentos_que_entraron_en_el_zip()
    {
        var ilegible = DocumentoDeTrabajador(_ana, _reconocimiento, Hoy.AddDays(-10), VigenciaDocumento.VenceEl(Hoy.AddDays(400)), "irrelevante", archivoInexistente: true);
        var epi = DocumentoDeTrabajador(_ana, _epi, Hoy.AddDays(-10), VigenciaDocumento.VenceEl(Hoy.AddDays(100)), "epi");
        var vencido = DocumentoDeTrabajador(_luis, _epi, Hoy.AddDays(-500), VigenciaDocumento.VenceEl(Hoy.AddDays(-3)), "vencido");

        var paquete = await ConstruirAsync();

        // Es la lista con la que la descarga registra los accesos sensibles (DEC-36):
        // ni el que no se pudo abrir ni el vencido entregan contenido.
        paquete!.Documentos.Should().ContainSingle()
            .Which.Should().Be(new DocumentoEnPaquete(epi.Id, _epi.Id));
        paquete.Documentos.Select(d => d.DocumentoId).Should().NotContain([ilegible.Id, vencido.Id]);
    }

    [Fact]
    public async Task Construir_no_genera_nada_para_un_centro_sin_gestion_cae()
    {
        DocumentoDeTrabajador(_ana, _epi, Hoy.AddDays(-10), VigenciaDocumento.VenceEl(Hoy.AddDays(100)), "epi-vigente");
        _centro.EstablecerGestionCae(ModalidadGestionCae.SinGestionCae);

        (await ConstruirAsync()).Should().BeNull();
    }

    // ── Nombres de las entradas (LV-27) ──
    // Dentro del zip solo existen las carpetas que decide el servicio («Empresa», «Trabajadores») y
    // cada documento es un fichero plano dentro de una de ellas. El nombre sale del Tipo de documento
    // y del titular, que los escribe el usuario: una barra abría una subcarpeta, y el saneado dependía
    // del sistema donde corre el servidor (en Linux dejaba pasar «:», «?», «*»…) aunque el zip se abre
    // en Windows.

    [Fact]
    public async Task Un_nombre_sin_caracteres_especiales_sale_tal_cual()
    {
        DocumentoDeTrabajador(_ana, _reconocimiento, Hoy.AddDays(-10), VigenciaDocumento.VenceEl(Hoy.AddDays(100)), "ana-rm");
        DocumentoDeEmpresa(_seguro, Hoy.AddDays(-10), VigenciaDocumento.VenceEl(Hoy.AddDays(100)), "seguro");

        (await NombresDeEntradaAsync()).Should().BeEquivalentTo(
            "Trabajadores/Reconocimiento médico - Ana Garcia.pdf",
            "Empresa/Seguro RC - Contratista Demo SL.pdf");
    }

    [Fact]
    public async Task Una_barra_en_el_nombre_del_Tipo_de_documento_no_abre_una_subcarpeta()
    {
        // Los dos Tipos con barra que se exigen por defecto a toda Empresa.
        DocumentoDeEmpresa(TipoNuevo("RLC/TC1 + Recibo de pago", AmbitoAplicacion.Empresa), Hoy.AddDays(-10), VigenciaDocumento.VenceEl(Hoy.AddDays(100)), "rlc");
        DocumentoDeEmpresa(TipoNuevo("Recibo de pago RLC/TC1", AmbitoAplicacion.Empresa), Hoy.AddDays(-10), VigenciaDocumento.VenceEl(Hoy.AddDays(100)), "recibo");

        (await NombresDeEntradaAsync()).Should().BeEquivalentTo(
            "Empresa/RLC_TC1 + Recibo de pago - Contratista Demo SL.pdf",
            "Empresa/Recibo de pago RLC_TC1 - Contratista Demo SL.pdf");
    }

    [Fact]
    public async Task Una_barra_en_el_titular_no_abre_una_subcarpeta()
    {
        _empresa.Actualizar("Obras/Reformas Demo SL", "B12345674");
        var eva = TrabajadorQueAcude("Eva", "Ruiz/Sanz");
        DocumentoDeEmpresa(_seguro, Hoy.AddDays(-10), VigenciaDocumento.VenceEl(Hoy.AddDays(100)), "seguro");
        DocumentoDeTrabajador(eva, _epi, Hoy.AddDays(-10), VigenciaDocumento.VenceEl(Hoy.AddDays(100)), "eva-epi");

        (await NombresDeEntradaAsync()).Should().BeEquivalentTo(
            "Empresa/Seguro RC - Obras_Reformas Demo SL.pdf",
            "Trabajadores/Entrega de EPI - Eva Ruiz_Sanz.pdf");
    }

    [Theory]
    [InlineData('/')]
    [InlineData('\\')]
    [InlineData(':')]
    [InlineData('*')]
    [InlineData('?')]
    [InlineData('"')]
    [InlineData('<')]
    [InlineData('>')]
    [InlineData('|')]
    public async Task Cada_caracter_que_Windows_no_admite_se_sustituye_en_el_Tipo_y_en_el_titular(char caracter)
    {
        _empresa.Actualizar($"Demo{caracter}SL", "B12345674");
        DocumentoDeEmpresa(TipoNuevo($"Certificado{caracter}corriente", AmbitoAplicacion.Empresa), Hoy.AddDays(-10), VigenciaDocumento.VenceEl(Hoy.AddDays(100)), "certificado");

        (await NombresDeEntradaAsync()).Should().BeEquivalentTo("Empresa/Certificado_corriente - Demo_SL.pdf");
    }

    [Fact]
    public async Task Un_caracter_de_control_tambien_se_sustituye()
    {
        // Fuera del [Theory] para que el carácter no viaje en el nombre visible del caso.
        _empresa.Actualizar("Demo\tSL", "B12345674");
        DocumentoDeEmpresa(TipoNuevo("Certificado\u001Fcorriente", AmbitoAplicacion.Empresa), Hoy.AddDays(-10), VigenciaDocumento.VenceEl(Hoy.AddDays(100)), "certificado");

        (await NombresDeEntradaAsync()).Should().BeEquivalentTo("Empresa/Certificado_corriente - Demo_SL.pdf");
    }

    [Theory]
    [InlineData("Contratista Demo S.A.")]
    [InlineData("Contratista Demo S.A. ..")]
    public async Task Un_titular_acabado_en_puntos_o_espacios_no_los_deja_pegados_a_la_extension(string razonSocial)
    {
        _empresa.Actualizar(razonSocial, "B12345674");
        DocumentoDeEmpresa(_seguro, Hoy.AddDays(-10), VigenciaDocumento.VenceEl(Hoy.AddDays(100)), "seguro");

        (await NombresDeEntradaAsync()).Should().BeEquivalentTo("Empresa/Seguro RC - Contratista Demo S.A.pdf");
    }

    [Fact]
    public async Task Dos_documentos_cuyo_nombre_coincide_tras_sanear_viajan_los_dos_y_el_segundo_lleva_un_2()
    {
        DocumentoDeEmpresa(TipoNuevo("RLC/TC1", AmbitoAplicacion.Empresa), Hoy.AddDays(-10), VigenciaDocumento.VenceEl(Hoy.AddDays(100)), "con-barra");
        DocumentoDeEmpresa(TipoNuevo("RLC:TC1", AmbitoAplicacion.Empresa), Hoy.AddDays(-10), VigenciaDocumento.VenceEl(Hoy.AddDays(100)), "con-dos-puntos");

        var zip = LeerZip((await ConstruirAsync())!.Contenido);

        zip.Keys.Should().BeEquivalentTo(
            "Empresa/RLC_TC1 - Contratista Demo SL.pdf",
            "Empresa/RLC_TC1 - Contratista Demo SL (2).pdf");
        zip.Values.Should().BeEquivalentTo("con-barra", "con-dos-puntos");
    }

    [Fact]
    public async Task Dos_titulares_homonimos_con_el_mismo_Tipo_siguen_distinguiendose_con_un_2_antes_de_la_extension()
    {
        var otraAna = TrabajadorQueAcude("Ana", "Garcia");
        DocumentoDeTrabajador(_ana, _epi, Hoy.AddDays(-10), VigenciaDocumento.VenceEl(Hoy.AddDays(100)), "ana-epi");
        DocumentoDeTrabajador(otraAna, _epi, Hoy.AddDays(-10), VigenciaDocumento.VenceEl(Hoy.AddDays(100)), "otra-ana-epi");

        var zip = LeerZip((await ConstruirAsync())!.Contenido);

        zip.Keys.Should().BeEquivalentTo(
            "Trabajadores/Entrega de EPI - Ana Garcia.pdf",
            "Trabajadores/Entrega de EPI - Ana Garcia (2).pdf");
        zip.Values.Should().BeEquivalentTo("ana-epi", "otra-ana-epi");
    }

    [Fact]
    public async Task Dos_titulares_que_solo_difieren_en_mayusculas_no_dan_el_mismo_fichero_en_Windows()
    {
        // Windows no distingue mayúsculas en los nombres: sin el « (2)», al extraer el zip el segundo
        // fichero pisaría al primero.
        var anaEnMayusculas = TrabajadorQueAcude("ANA", "GARCIA");
        DocumentoDeTrabajador(_ana, _epi, Hoy.AddDays(-10), VigenciaDocumento.VenceEl(Hoy.AddDays(100)), "ana-epi");
        DocumentoDeTrabajador(anaEnMayusculas, _epi, Hoy.AddDays(-10), VigenciaDocumento.VenceEl(Hoy.AddDays(100)), "ana-mayusculas-epi");

        var zip = LeerZip((await ConstruirAsync())!.Contenido);

        zip.Values.Should().BeEquivalentTo("ana-epi", "ana-mayusculas-epi");
        zip.Keys.Should().ContainSingle(nombre => nombre.EndsWith(" (2).pdf", StringComparison.Ordinal), "la segunda entrada se distingue con « (2)»");
        zip.Keys.Select(nombre => nombre.ToUpperInvariant()).Should().OnlyHaveUniqueItems();
    }

    [Theory]
    [InlineData("doc.pdf ", "Empresa/Seguro RC - Contratista Demo SL.pdf")]
    [InlineData("doc.pdf  ", "Empresa/Seguro RC - Contratista Demo SL.pdf")]
    [InlineData("doc.pdf. ", "Empresa/Seguro RC - Contratista Demo SL")] // la extensión que queda es «. »: se va entera
    public async Task Una_extension_acabada_en_puntos_o_espacios_no_los_deja_al_final_del_fichero(string nombreArchivoOriginal, string entradaEsperada)
    {
        var archivo = await _almacenamiento.GuardarAsync(new MemoryStream("seguro"u8.ToArray()), nombreArchivoOriginal);
        _documentos.ListaDocumentos.Add(Documento.DeEmpresa(_empresa.Id, _seguro.Id, Hoy.AddDays(-10), VigenciaDocumento.VenceEl(Hoy.AddDays(100)), archivo));

        (await NombresDeEntradaAsync()).Should().BeEquivalentTo(entradaEsperada);
    }

    private async Task<IEnumerable<string>> NombresDeEntradaAsync() =>
        LeerZip((await ConstruirAsync())!.Contenido).Keys;

    private TipoDocumento TipoNuevo(string nombre, AmbitoAplicacion ambito)
    {
        var tipo = NuevoTipo(nombre, ambito);
        _tipos.ListaTiposDocumento.Add(tipo);
        return tipo;
    }

    private Trabajador TrabajadorQueAcude(string nombre, string apellidos)
    {
        var trabajador = Trabajador.DeEmpresa(_empresa.Id, nombre, apellidos, "00000000T");
        _trabajadores.ListaTrabajadores.Add(trabajador);
        _visitas.ListaVisitasTrabajadores.Add(new VisitaTrabajador(_visita.Id, trabajador.Id));
        return trabajador;
    }

    // ---- Selección de asistentes y registro del acceso a lo sensible

    /// <summary>Anota cada registro pedido; con <c>Falla</c>, se comporta como el servicio real cuando no queda constancia (falla en cerrado).</summary>
    internal sealed class RegistroAccesoQueAnota : IRegistroAccesoDocumentoSensibleService
    {
        public List<(Guid DocumentoId, TipoAccesoDocumentoSensible Tipo)> Registrados { get; } = [];
        public List<Guid> Senales { get; } = [];
        public Action? AlEmitir { get; set; }
        public bool AgotarTiempoEnElSegundo { get; set; }
        public bool Falla { get; set; }

        public ILoteAccesosSensibles IniciarLote() => new Lote(this);

        private sealed class Lote(RegistroAccesoQueAnota registro) : ILoteAccesosSensibles
        {
            private readonly List<Guid> _pendientes = [];

            public async Task RegistrarSiSensibleAsync(Guid documentoId, TipoAccesoDocumentoSensible tipoAcceso,
                CancellationToken cancellationToken = default)
            {
                await registro.RegistrarSiSensibleAsync(documentoId, tipoAcceso, cancellationToken);
                _pendientes.Add(documentoId);
            }

            public Task EmitirSenalesAsync(CancellationToken cancellationToken = default)
            {
                registro.Senales.AddRange(_pendientes);
                _pendientes.Clear();
                registro.AlEmitir?.Invoke();
                return Task.CompletedTask;
            }
        }

        public Task RegistrarSiSensibleAsync(Guid documentoId, TipoAccesoDocumentoSensible tipoAcceso, CancellationToken cancellationToken = default)
        {
            if (Falla) throw new InvalidOperationException("sin constancia");
            if (AgotarTiempoEnElSegundo && Registrados.Count == 1) throw new TimeoutException();
            Registrados.Add((documentoId, tipoAcceso));
            return Task.CompletedTask;
        }

        public Task RegistrarSiSensibleAsync(Guid recursoId, Guid tipoDocumentoId, TipoAccesoDocumentoSensible tipoAcceso, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    [Fact]
    public async Task El_paquete_automatico_registra_como_apertura_cada_documento_que_viaja()
    {
        var epi = DocumentoDeTrabajador(_ana, _epi, Hoy.AddDays(-30), VigenciaDocumento.VenceEl(Hoy.AddDays(300)), "epi");
        var formacion = DocumentoDeTrabajador(_luis, _formacion, Hoy.AddDays(-30), VigenciaDocumento.NoCaduca, "formacion");
        DocumentoDeTrabajador(_ana, _reconocimiento, Hoy.AddDays(-30), VigenciaDocumento.NoCaduca, "ausente", archivoInexistente: true);
        DocumentoDeTrabajador(_luis, _reconocimiento, Hoy.AddDays(-100), VigenciaDocumento.VenceEl(Hoy.AddDays(-1)), "vencido");

        await GenerarAsync();

        _registro.Registrados.Should().BeEquivalentTo(new[]
        {
            (epi.Id, TipoAccesoDocumentoSensible.Apertura),
            (formacion.Id, TipoAccesoDocumentoSensible.Apertura),
        });
        LeerZip().Should().HaveCount(2);
    }

    [Fact]
    public async Task Si_el_acceso_no_queda_registrado_el_paquete_automatico_no_sale()
    {
        DocumentoDeTrabajador(_ana, _epi, Hoy.AddDays(-30), VigenciaDocumento.VenceEl(Hoy.AddDays(300)), "epi");
        _registro.Falla = true;
        var archivosIniciales = _almacenamiento.ArchivosGuardados;

        var generar = () => GenerarAsync();

        await generar.Should().ThrowAsync<InvalidOperationException>();
        _conversacion.Mensajes.Should().BeEmpty("sin constancia del acceso, el adjunto no se añade");
        _almacenamiento.ArchivosGuardados.Should().Be(archivosIniciales);
    }

    [Fact]
    public async Task Sin_reintento_el_timeout_en_la_segunda_apertura_impide_entregar_el_zip()
    {
        _centros.ListaCanalesGestionDocumental.Add(CanalGestionDocumental.PorEmail(_centro.Id, "Acceso", "acceso@example.com", null));
        DocumentoDeTrabajador(_ana, _epi, Hoy.AddDays(-30), VigenciaDocumento.NoCaduca, "epi");
        DocumentoDeTrabajador(_luis, _formacion, Hoy.AddDays(-30), VigenciaDocumento.NoCaduca, "formacion");
        _registro.AgotarTiempoEnElSegundo = true;

        var descargar = () => DescargarAsync(new AlcanceDatosServiceFalso(tieneAccesoTotal: true), paraDescargar: true);

        await descargar.Should().ThrowAsync<TimeoutException>();
        _registro.Registrados.Should().ContainSingle();
        _registro.Senales.Should().BeEmpty();
    }

    [Fact]
    public async Task La_descarga_manual_registra_solo_los_documentos_incorporados()
    {
        var incluido = DocumentoDeTrabajador(_ana, _reconocimiento, Hoy.AddDays(-30), VigenciaDocumento.NoCaduca, "incluido");
        DocumentoDeTrabajador(_luis, _epi, Hoy.AddDays(-30), VigenciaDocumento.NoCaduca, "ausente", archivoInexistente: true);
        _centros.ListaCanalesGestionDocumental.Add(CanalGestionDocumental.PorEmail(_centro.Id, "Acceso", "acceso@example.com", null));
        var resultado = await DescargarAsync(new AlcanceDatosServiceFalso(tieneAccesoTotal: true));

        resultado.EsExitoso.Should().BeTrue();
        LeerZip(resultado.Valor.Contenido).Values.Should().BeEquivalentTo(["incluido"]);
        _registro.Registrados.Should().Equal((incluido.Id, TipoAccesoDocumentoSensible.Apertura));
    }

    [Fact]
    public async Task Con_la_Sesion_Privilegiada_cerrada_en_otra_pestana_Soporte_no_descarga_aunque_la_memo_la_conserve()
    {
        DocumentoDeTrabajador(_ana, _reconocimiento, Hoy.AddDays(-30), VigenciaDocumento.NoCaduca, "incluido");
        _centros.ListaCanalesGestionDocumental.Add(CanalGestionDocumental.PorEmail(_centro.Id, "Acceso", "acceso@example.com", null));
        // Actor de Plataforma TALVEG: sin rol efectivo en el Tenant objetivo.
        var sesionMemoizada = new SesionMemoizadaRevocada(new SesionPrivilegiadaActiva(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), CapacidadPrivilegio.SoporteLectura, null));
        var handler = new ObtenerPaqueteDocumentalVisitaQueryHandler(
            _visitas, _centros, new AlcanceDatosServiceFalso(), CrearServicio(),
            new CurrentUserServiceFalso(Guid.NewGuid()), sesionMemoizada);

        var resultado = await handler.Handle(new ObtenerPaqueteDocumentalVisitaQuery(_visita.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeFalse();
        resultado.Error.Codigo.Should().Be(ObtenerPaqueteDocumentalVisitaQueryHandler.RolSinDescarga.Codigo);
        _registro.Registrados.Should().BeEmpty();
    }

    [Fact]
    public async Task La_descarga_incluye_a_los_dos_Trabajadores_vinculados_aunque_solo_uno_sea_visible()
    {
        DocumentoDeTrabajador(_ana, _epi, Hoy.AddDays(-30), VigenciaDocumento.VenceEl(Hoy.AddDays(300)), "epi-ana");
        DocumentoDeTrabajador(_luis, _epi, Hoy.AddDays(-30), VigenciaDocumento.VenceEl(Hoy.AddDays(300)), "epi-luis");
        _centros.ListaCanalesGestionDocumental.Add(CanalGestionDocumental.PorEmail(_centro.Id, "Acceso", "acceso@example.com", null));
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            centroIdsParaGestion: [_centro.Id], trabajadorIdsVisibles: [_ana.Id]);

        var resultado = await DescargarAsync(alcance);

        resultado.EsExitoso.Should().BeTrue();
        LeerZip(resultado.Valor.Contenido).Values.Should().BeEquivalentTo(["epi-ana", "epi-luis"]);
    }

    [Fact]
    public async Task La_descarga_excluye_al_Trabajador_visible_de_la_misma_Empresa_vinculado_solo_a_otra_Visita()
    {
        var trabajadorDeOtraVisita = Trabajador.DeEmpresa(_empresa.Id, "Rosa", "Perez", "00000001R");
        var otraVisita = new Visita(_centro.Id, Hoy.AddDays(3), Hoy.AddDays(4), null);
        _trabajadores.ListaTrabajadores.Add(trabajadorDeOtraVisita);
        _visitas.ListaVisitas.Add(otraVisita);
        _visitas.ListaVisitasTrabajadores.Add(new VisitaTrabajador(otraVisita.Id, trabajadorDeOtraVisita.Id));
        DocumentoDeTrabajador(trabajadorDeOtraVisita, _epi, Hoy.AddDays(-30), VigenciaDocumento.NoCaduca, "epi-otra-visita");
        DocumentoDeTrabajador(_ana, _epi, Hoy.AddDays(-30), VigenciaDocumento.NoCaduca, "epi-ana");
        _centros.ListaCanalesGestionDocumental.Add(CanalGestionDocumental.PorEmail(_centro.Id, "Acceso", "acceso@example.com", null));
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            centroIdsParaGestion: [_centro.Id], trabajadorIdsVisibles: [_ana.Id, trabajadorDeOtraVisita.Id]);

        var resultado = await DescargarAsync(alcance);

        resultado.EsExitoso.Should().BeTrue();
        LeerZip(resultado.Valor.Contenido).Values.Should().BeEquivalentTo(["epi-ana"]);
    }

    [Fact]
    public async Task La_descarga_falla_si_el_Centro_no_es_visible_para_gestion()
    {
        DocumentoDeTrabajador(_ana, _epi, Hoy.AddDays(-30), VigenciaDocumento.NoCaduca, "epi-ana");
        _centros.ListaCanalesGestionDocumental.Add(CanalGestionDocumental.PorEmail(_centro.Id, "Acceso", "acceso@example.com", null));
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            centroIdsParaGestion: [], trabajadorIdsVisibles: [_ana.Id]);

        var resultado = await DescargarAsync(alcance);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Should().Be(ObtenerSolicitudAccesoCorreoQueryHandler.NoEncontrada);
        _registro.Registrados.Should().BeEmpty();
    }

    [Fact]
    public async Task Manda_el_plazo_del_Centro_de_la_Visita_y_no_el_de_otro_Centro()
    {
        var otroCentro = Guid.NewGuid();
        _tipos.ListaTiposDocumentoCentros.AddRange([
            new TipoDocumentoCentro(_reconocimiento.Id, _centro.Id, incluido: true, periodicidadEspecialMeses: 6, bloqueaAcceso: true, toleranciaDias: 90),
            new TipoDocumentoCentro(_epi.Id, otroCentro, incluido: true, periodicidadEspecialMeses: 1)
        ]);
        DocumentoDeTrabajador(_ana, _reconocimiento, Hoy.AddDays(-240), VigenciaDocumento.VenceEl(Hoy.AddDays(125)), "vencido-en-el-centro");
        DocumentoDeTrabajador(_luis, _reconocimiento, Hoy.AddDays(-30), VigenciaDocumento.VenceEl(Hoy.AddDays(335)), "dentro-del-plazo");
        DocumentoDeTrabajador(_ana, _epi, Hoy.AddDays(-240), VigenciaDocumento.VenceEl(Hoy.AddDays(125)), "plazo-de-otro-centro");

        await GenerarAsync();

        LeerZip().Values.Should().BeEquivalentTo("dentro-del-plazo", "plazo-de-otro-centro");
        _logger.Entradas.Should().Contain(e => e.Mensaje.Contains("solo existen copias vencidas") && e.Mensaje.Contains(_ana.Id.ToString()));
    }

    /// <summary>Decisión de Chris (2026-12-26): lo que el Centro excluye no se le envía, sea de quien sea.</summary>
    [Fact]
    public async Task Un_tipo_que_el_Centro_de_la_Visita_excluye_no_viaja_ni_se_senala_como_vencido()
    {
        var montajes = new Empresa("Montajes Demo SL");
        _empresas.ListaEmpresas.Add(montajes);
        _empresas.ListaRelacionesEmpresariales.Add(RelacionEmpresarial.Crear(montajes.Id, _centro.EmpresaId, DateTime.UtcNow.AddDays(-30)));
        var elena = Trabajador.DeSubcontrata(montajes.Id, "Elena", "Mora", "00000005M");
        _trabajadores.ListaTrabajadores.Add(elena);
        _visitas.ListaVisitasTrabajadores.Add(new VisitaTrabajador(_visita.Id, elena.Id));
        _tipos.ListaTiposDocumentoCentros.AddRange([
            new TipoDocumentoCentro(_reconocimiento.Id, _centro.Id, incluido: false),
            new TipoDocumentoCentro(_seguro.Id, _centro.Id, incluido: false),
            new TipoDocumentoCentro(_epi.Id, Guid.NewGuid(), incluido: false)
        ]);
        DocumentoDeTrabajador(_ana, _reconocimiento, Hoy.AddDays(-10), VigenciaDocumento.NoCaduca, "reconocimiento-ana");
        DocumentoDeTrabajador(_luis, _reconocimiento, Hoy.AddDays(-400), VigenciaDocumento.VenceEl(Hoy.AddDays(-35)), "reconocimiento-vencido");
        DocumentoDeTrabajador(elena, _reconocimiento, Hoy.AddDays(-10), VigenciaDocumento.NoCaduca, "reconocimiento-elena");
        DocumentoDeEmpresa(_seguro, Hoy.AddDays(-10), VigenciaDocumento.NoCaduca, "seguro");
        _documentos.ListaDocumentos.Add(Documento.DeEmpresa(montajes.Id, _seguro.Id, Hoy.AddDays(-10), VigenciaDocumento.NoCaduca, Guardar("seguro-montajes")));
        var epi = DocumentoDeTrabajador(_ana, _epi, Hoy.AddDays(-10), VigenciaDocumento.NoCaduca, "excluido-solo-en-otro-centro");
        DocumentoDeTrabajador(_ana, _formacion, Hoy.AddDays(-10), VigenciaDocumento.NoCaduca, "sin-regla-en-el-centro");

        var paquete = await ConstruirAsync();

        LeerZip(paquete!.Contenido).Values.Should().BeEquivalentTo("excluido-solo-en-otro-centro", "sin-regla-en-el-centro");
        paquete.Fuera.Vencidos.Should().BeEmpty("a ese Centro no le hace falta");
        (await CrearServicio().LoQueNoViajaraAsync(_visita.Id)).Vencidos.Should().BeEmpty();
        _registro.Registrados.Should().HaveCount(2).And.Contain((epi.Id, TipoAccesoDocumentoSensible.Apertura));
    }

    [Fact]
    public async Task Si_el_Centro_excluye_todo_lo_que_hay_no_se_arma_el_paquete()
    {
        _tipos.ListaTiposDocumentoCentros.Add(new TipoDocumentoCentro(_epi.Id, _centro.Id, incluido: false));
        SembrarDocumento();

        (await ConstruirAsync()).Should().BeNull();
        _registro.Registrados.Should().BeEmpty();
    }

    /// <summary>Decisión de Chris (2026-12-26): un archivo dañado no impide enviar lo demás, y se dice cuál falta.</summary>
    [Fact]
    public async Task Lo_que_no_se_puede_abrir_se_nombra_y_el_resto_se_envia()
    {
        DocumentoDeTrabajador(_ana, _reconocimiento, Hoy.AddDays(-10), VigenciaDocumento.NoCaduca, "irrelevante", archivoInexistente: true);
        DocumentoDeTrabajador(_luis, _formacion, Hoy.AddDays(-10), VigenciaDocumento.NoCaduca, "irrelevante", archivoInexistente: true);
        DocumentoDeTrabajador(_luis, _formacion, Hoy.AddDays(-30), VigenciaDocumento.NoCaduca, "copia-de-reserva");
        DocumentoDeTrabajador(_luis, _epi, Hoy.AddDays(-400), VigenciaDocumento.VenceEl(Hoy.AddDays(-35)), "vencido");

        var paquete = await ConstruirAsync();
        await GenerarAsync();

        paquete!.Fuera.SinArchivo.Should().Equal(new DocumentoFueraDelPaquete(_reconocimiento.Nombre, "Ana Garcia"));
        paquete.Fuera.Vencidos.Should().Equal(new DocumentoFueraDelPaquete(_epi.Nombre, "Luis Perez"));
        LeerZip(paquete.Contenido).Values.Should().Equal("copia-de-reserva");
        LeerZip().Values.Should().Equal("copia-de-reserva");
        _conversacion.Mensajes.Single().CuerpoHtml.Should().Contain("su archivo no se puede abrir: Reconocimiento m&#233;dico - Ana Garcia.")
            .And.NotContain(_formacion.Nombre, "de esa viajó la copia de reserva");
    }

    /// <summary>La descarga no pasa por ninguna pantalla que lo diga: lo dice el propio zip.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_descarga_directa_lleva_el_indice_de_lo_que_no_se_pudo_abrir(bool paraDescargar)
    {
        _centros.ListaCanalesGestionDocumental.Add(CanalGestionDocumental.PorEmail(_centro.Id, "Acceso", "acceso@example.com", null));
        DocumentoDeTrabajador(_ana, _reconocimiento, Hoy.AddDays(-10), VigenciaDocumento.NoCaduca, "irrelevante", archivoInexistente: true);
        SembrarDocumento();

        var descarga = await DescargarAsync(new AlcanceDatosServiceFalso(tieneAccesoTotal: true), paraDescargar);

        var indice = LeerZip(descarga.Valor.Contenido).SingleOrDefault(e => e.Key.StartsWith("LEEME", StringComparison.Ordinal)).Value;
        if (paraDescargar)
            indice.Should().Contain("- Reconocimiento médico - Ana Garcia").And.NotContain(_epi.Nombre);
        else
            indice.Should().BeNull("en «Enviar por correo» lo dice el compositor");
        descarga.Valor.Fuera!.SinArchivo.Should().ContainSingle();
    }

    [Fact]
    public async Task Si_no_se_abre_ningun_archivo_la_descarga_lo_dice_y_no_que_falte_documentacion()
    {
        _centros.ListaCanalesGestionDocumental.Add(CanalGestionDocumental.PorEmail(_centro.Id, "Acceso", "acceso@example.com", null));
        DocumentoDeTrabajador(_ana, _reconocimiento, Hoy.AddDays(-10), VigenciaDocumento.NoCaduca, "irrelevante", archivoInexistente: true);

        var descarga = await DescargarAsync(new AlcanceDatosServiceFalso(tieneAccesoTotal: true));

        descarga.Error.Should().Be(ObtenerPaqueteDocumentalVisitaQueryHandler.SinArchivos);
        await FluentActions.Awaiting(() => GenerarAsync()).Should().ThrowAsync<PaqueteDocumentalSinArchivosException>();
        _conversacion.Mensajes.Should().BeEmpty("un paquete sin ningún documento no se adjunta al hilo");
        _registro.Registrados.Should().BeEmpty();
    }

    [Fact]
    public async Task Dentro_del_plazo_del_Centro_se_elige_y_se_avisa_como_siempre()
    {
        _tipos.ListaTiposDocumentoCentros.AddRange([
            new TipoDocumentoCentro(_formacion.Id, _centro.Id, incluido: true, periodicidadEspecialMeses: 12),
            new TipoDocumentoCentro(_reconocimiento.Id, _centro.Id, incluido: true, periodicidadEspecialMeses: 12)
        ]);
        DocumentoDeTrabajador(_ana, _formacion, Hoy.AddDays(-30), VigenciaDocumento.VenceEl(Hoy.AddDays(700)), "confirmada");
        DocumentoDeTrabajador(_ana, _formacion, Hoy.AddDays(-30), VigenciaDocumento.SinConfirmar, "sin-confirmar");
        DocumentoDeTrabajador(_luis, _reconocimiento, Hoy.AddDays(-30), VigenciaDocumento.SinConfirmar, "unica-sin-confirmar");

        await GenerarAsync();

        LeerZip().Values.Should().BeEquivalentTo("confirmada", "unica-sin-confirmar");
        _logger.Entradas.Should().ContainSingle(e =>
            e.Mensaje.Contains("sin vigencia confirmada") && e.Mensaje.Contains(_luis.Id.ToString()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_plazo_del_Centro_vence_lo_sin_confirmar_pero_no_lo_que_no_caduca(bool noCaduca)
    {
        _tipos.ListaTiposDocumentoCentros.Add(
            new TipoDocumentoCentro(_formacion.Id, _centro.Id, incluido: true, periodicidadEspecialMeses: 6));
        DocumentoDeTrabajador(_ana, _epi, Hoy.AddDays(-30), VigenciaDocumento.NoCaduca, "epi");
        DocumentoDeTrabajador(_ana, _formacion, Hoy.AddDays(-240),
            noCaduca ? VigenciaDocumento.NoCaduca : VigenciaDocumento.SinConfirmar, "formacion");

        await GenerarAsync();

        LeerZip().Values.Should().BeEquivalentTo(noCaduca ? ["epi", "formacion"] : new[] { "epi" });
    }

    [Fact]
    public async Task El_adjunto_lleva_un_seguro_por_Empresa_del_Centro_y_por_Subcontrata_con_asistentes()
    {
        var montajes = new Empresa("Montajes Demo SL");
        var obras = new Empresa("Obras Demo SL");
        var transporte = new Empresa("Transporte Demo SL");
        var inicio = DateTime.UtcNow.AddDays(-30);
        _empresas.ListaEmpresas.AddRange([montajes, obras, transporte]);
        _empresas.ListaRelacionesEmpresariales.AddRange([
            RelacionEmpresarial.Crear(montajes.Id, _centro.EmpresaId, inicio),
            RelacionEmpresarial.Crear(obras.Id, _centro.EmpresaId, inicio),
            RelacionEmpresarial.Crear(transporte.Id, _centro.EmpresaId, inicio)
        ]);
        var elena = Trabajador.DeSubcontrata(montajes.Id, "Elena", "Mora", "00000005M");
        var pablo = Trabajador.DeSubcontrata(montajes.Id, "Pablo", "Cano", "00000002W");
        var rosa = Trabajador.DeSubcontrata(obras.Id, "Rosa", "Perez", "00000001R");
        var juan = Trabajador.DeSubcontrata(transporte.Id, "Juan", "Soto", "00000003A");
        _trabajadores.ListaTrabajadores.AddRange([elena, pablo, rosa, juan]);
        _visitas.ListaVisitasTrabajadores.AddRange([
            new VisitaTrabajador(_visita.Id, elena.Id),
            new VisitaTrabajador(_visita.Id, pablo.Id),
            new VisitaTrabajador(_visita.Id, rosa.Id)
        ]);

        Documento Seguro(Empresa empresa, int antiguedad, string contenido) =>
            Documento.DeEmpresa(empresa.Id, _seguro.Id, Hoy.AddDays(-antiguedad), VigenciaDocumento.NoCaduca, Guardar(contenido));

        var principal = Seguro(_empresa, 30, "principal");
        var deMontajes = Seguro(montajes, 20, "montajes");
        var deObras = Seguro(obras, 10, "obras");
        _documentos.ListaDocumentos.AddRange([
            principal, deMontajes, deObras, Seguro(montajes, 90, "anterior"), Seguro(transporte, 5, "transporte")
        ]);

        await GenerarAsync();

        LeerZip().Should().Equal(new Dictionary<string, string>
        {
            ["Empresa/Seguro RC - Contratista Demo SL.pdf"] = "principal",
            ["Empresa/Seguro RC - Montajes Demo SL.pdf"] = "montajes",
            ["Empresa/Seguro RC - Obras Demo SL.pdf"] = "obras"
        });
        _registro.Registrados.Should().BeEquivalentTo(new[]
        {
            (principal.Id, TipoAccesoDocumentoSensible.Apertura),
            (deMontajes.Id, TipoAccesoDocumentoSensible.Apertura),
            (deObras.Id, TipoAccesoDocumentoSensible.Apertura)
        });
    }

    /// <summary>Quien envía el paquete ve antes qué no lleva: también lo que solo vence para el Centro y lo de la Subcontrata.</summary>
    [Fact]
    public async Task Lo_que_no_viaja_por_vencido_se_senala_con_su_titular_y_sin_registrar_accesos()
    {
        var montajes = new Empresa("Montajes Demo SL");
        _empresas.ListaEmpresas.Add(montajes);
        _empresas.ListaRelacionesEmpresariales.Add(RelacionEmpresarial.Crear(montajes.Id, _centro.EmpresaId, DateTime.UtcNow.AddDays(-30)));
        var elena = Trabajador.DeSubcontrata(montajes.Id, "Elena", "Mora", "00000005M");
        _trabajadores.ListaTrabajadores.Add(elena);
        _visitas.ListaVisitasTrabajadores.Add(new VisitaTrabajador(_visita.Id, elena.Id));
        _documentos.ListaDocumentos.Add(Documento.DeEmpresa(
            montajes.Id, _seguro.Id, Hoy.AddDays(-400), VigenciaDocumento.VenceEl(Hoy.AddDays(-35)), Guardar("seguro-vencido")));
        _tipos.ListaTiposDocumentoCentros.Add(
            new TipoDocumentoCentro(_reconocimiento.Id, _centro.Id, incluido: true, periodicidadEspecialMeses: 6));
        DocumentoDeTrabajador(_ana, _reconocimiento, Hoy.AddDays(-240), VigenciaDocumento.VenceEl(Hoy.AddDays(125)), "vencido-en-el-centro");
        DocumentoDeTrabajador(_luis, _reconocimiento, Hoy.AddDays(-30), VigenciaDocumento.VenceEl(Hoy.AddDays(335)), "dentro-del-plazo");

        var fuera = (await CrearServicio().LoQueNoViajaraAsync(_visita.Id)).Vencidos;

        fuera.Should().BeEquivalentTo([
            new DocumentoFueraDelPaquete(_reconocimiento.Nombre, "Ana Garcia"),
            new DocumentoFueraDelPaquete(_seguro.Nombre, "Montajes Demo SL")
        ]);
        _registro.Registrados.Should().BeEmpty("mirar qué falta no abre ningún documento");
    }

    /// <summary>La renuncia no viaja, pero no ha vencido: no se le dice a nadie que sí.</summary>
    [Fact]
    public async Task Una_renuncia_no_se_senala_como_vencida()
    {
        var aptitud = NuevoTipo("Certificado de aptitud médica", AmbitoAplicacion.Trabajador);
        aptitud.EstablecerDatosAdicionales(DatosAdicionalesDocumento.Renuncia);
        _tipos.ListaTiposDocumento.Add(aptitud);
        DocumentoDeTrabajador(_ana, aptitud, Hoy.AddDays(-30), VigenciaDocumento.NoCaduca, "renuncia")
            .EstablecerDatosAdicionales(aptitud, horas: null, nivel: null, esRenuncia: true);
        DocumentoDeTrabajador(_luis, _epi, Hoy.AddDays(-400), VigenciaDocumento.VenceEl(Hoy.AddDays(-35)), "epi-vencido");

        var fuera = (await CrearServicio().LoQueNoViajaraAsync(_visita.Id)).Vencidos;

        fuera.Should().ContainSingle().Which.TipoDocumento.Should().Be(_epi.Nombre);
    }

    [Fact]
    public async Task La_descarga_excluye_al_Trabajador_que_sigue_vinculado_tras_cerrar_la_Relacion_Empresarial_de_su_Subcontrata()
    {
        var empresaSubcontratista = new Empresa("Montajes Demo SL");
        var ahora = DateTime.UtcNow;
        var relacion = RelacionEmpresarial.Crear(empresaSubcontratista.Id, _centro.EmpresaId, ahora.AddDays(-30));
        _empresas.ListaEmpresas.Add(empresaSubcontratista);
        _empresas.ListaRelacionesEmpresariales.Add(relacion);

        var elena = Trabajador.DeSubcontrata(empresaSubcontratista.Id, "Elena", "Mora", "00000005M");
        var vinculoElena = new VisitaTrabajador(_visita.Id, elena.Id);
        _trabajadores.ListaTrabajadores.Add(elena);
        _visitas.ListaVisitasTrabajadores.RemoveAll(vinculo => vinculo.TrabajadorId == _luis.Id);
        _visitas.ListaVisitasTrabajadores.Add(vinculoElena);
        DocumentoDeTrabajador(_ana, _epi, Hoy.AddDays(-30), VigenciaDocumento.NoCaduca, "epi-ana");
        DocumentoDeTrabajador(elena, _epi, Hoy.AddDays(-30), VigenciaDocumento.NoCaduca, "epi-elena");
        _documentos.ListaDocumentos.Add(Documento.DeEmpresa(
            empresaSubcontratista.Id, _seguro.Id, Hoy.AddDays(-30), VigenciaDocumento.NoCaduca, Guardar("seguro-montajes")));
        _centros.ListaCanalesGestionDocumental.Add(CanalGestionDocumental.PorEmail(_centro.Id, "Acceso", "acceso@example.com", null));
        var alcance = new AlcanceDatosServiceFalso();

        var descargaConRelacionVigente = await DescargarAsync(alcance);

        descargaConRelacionVigente.EsExitoso.Should().BeTrue();
        LeerZip(descargaConRelacionVigente.Valor.Contenido).Should().Equal(new Dictionary<string, string>
        {
            ["Trabajadores/Entrega de EPI - Ana Garcia.pdf"] = "epi-ana",
            ["Trabajadores/Entrega de EPI - Elena Mora.pdf"] = "epi-elena",
            ["Empresa/Seguro RC - Montajes Demo SL.pdf"] = "seguro-montajes"
        });

        relacion.Cerrar(ahora);
        var descargaConRelacionCerrada = await DescargarAsync(alcance);

        _visitas.ListaVisitasTrabajadores.Should().Contain(vinculoElena);
        descargaConRelacionCerrada.EsExitoso.Should().BeTrue();
        LeerZip(descargaConRelacionCerrada.Valor.Contenido).Should().Equal(new Dictionary<string, string>
        {
            ["Trabajadores/Entrega de EPI - Ana Garcia.pdf"] = "epi-ana"
        });
    }

    /// <summary>El correo nombra a los mismos que admite el paquete; a quien no, se lo dice a la pantalla.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_solicitud_nombra_solo_a_quien_admite_el_paquete(bool relacionCerrada)
    {
        var montajes = new Empresa("Montajes Demo SL");
        var relacion = RelacionEmpresarial.Crear(montajes.Id, _centro.EmpresaId, DateTime.UtcNow.AddDays(-30));
        if (relacionCerrada)
            relacion.Cerrar(DateTime.UtcNow);
        _empresas.ListaEmpresas.Add(montajes);
        _empresas.ListaRelacionesEmpresariales.Add(relacion);
        var elena = Trabajador.DeSubcontrata(montajes.Id, "Elena", "Mora", "00000005M");
        _trabajadores.ListaTrabajadores.Add(elena);
        _visitas.ListaVisitasTrabajadores.Add(new VisitaTrabajador(_visita.Id, elena.Id));
        DocumentoDeTrabajador(_ana, _epi, Hoy.AddDays(-30), VigenciaDocumento.NoCaduca, "epi-ana");
        DocumentoDeTrabajador(elena, _epi, Hoy.AddDays(-30), VigenciaDocumento.NoCaduca, "epi-elena");
        _centros.ListaCanalesGestionDocumental.Add(CanalGestionDocumental.PorEmail(_centro.Id, "Acceso", "acceso@example.com", null));
        var alcance = new AlcanceDatosServiceFalso();

        var viaja = LeerZip((await DescargarAsync(alcance)).Valor.Contenido).Keys.Any(k => k.Contains("Elena Mora"));
        var solicitud = (await new ObtenerSolicitudAccesoCorreoQueryHandler(
                _visitas, _centros, _empresas, _trabajadores, alcance, CrearServicio())
            .Handle(new ObtenerSolicitudAccesoCorreoQuery(_visita.Id), CancellationToken.None)).Valor;

        viaja.Should().Be(!relacionCerrada);
        solicitud.Cuerpo.Contains("Elena Mora").Should().Be(viaja);
        solicitud.Cuerpo.Contains("de las subcontratas que asisten").Should().Be(viaja);
        solicitud.Cuerpo.Should().Contain("Ana Garcia");
        solicitud.PersonasFueraDelPaquete.Should().Equal(viaja ? [] : ["Elena Mora"]);
    }

    [Fact]
    public async Task El_paquete_no_incluye_a_un_Trabajador_de_la_Visita_de_otra_Empresa()
    {
        var ajeno = Trabajador.DeEmpresa(Guid.NewGuid(), "Rosa", "Ajena", "00000001R");
        _trabajadores.ListaTrabajadores.Add(ajeno);
        _visitas.ListaVisitasTrabajadores.Add(new VisitaTrabajador(_visita.Id, ajeno.Id));
        DocumentoDeTrabajador(ajeno, _reconocimiento, Hoy.AddDays(-30), VigenciaDocumento.VenceEl(Hoy.AddDays(300)), "aptitud-ajena");
        DocumentoDeTrabajador(_ana, _epi, Hoy.AddDays(-30), VigenciaDocumento.VenceEl(Hoy.AddDays(300)), "epi-ana");

        var paquete = await ConstruirAsync();

        LeerZip(paquete!.Contenido).Values.Should().BeEquivalentTo(["epi-ana"],
            "la aptitud médica de un Trabajador de otra Empresa nunca viaja al Centro");
        paquete.Fuera.Personas.Should().Equal(["Rosa Ajena"], "el compositor avisa de quién se queda fuera");
    }

    /// <summary>La generada para otro Cliente empresarial es la más reciente: si se eligiera antes de apartarla, taparía la buena.</summary>
    [Fact]
    public async Task Lo_hecho_para_un_Tenant_TCE_no_viaja_aunque_sea_lo_mas_reciente()
    {
        var general = DocumentoDeTrabajador(_ana, _epi, Hoy.AddDays(-30), VigenciaDocumento.NoCaduca, "epi-general");
        _documentos.ListaDocumentos.Add(Documento.DeTrabajador(
            _ana.Id, _epi.Id, Hoy, VigenciaDocumento.NoCaduca, general.ArchivoUrl,
            destinatario: new DestinatarioDocumento(Guid.NewGuid(), Guid.NewGuid())));
        var deUnTce = DocumentoDeTrabajador(_ana, _epi, Hoy, VigenciaDocumento.NoCaduca, "epi-de-un-tce");
        _documentos.ListaDocumentos[_documentos.ListaDocumentos.IndexOf(deUnTce)] = Documento.DeTrabajador(
            _ana.Id, _epi.Id, Hoy, VigenciaDocumento.NoCaduca, deUnTce.ArchivoUrl, destinatario: new DestinatarioDocumento(Guid.NewGuid()));

        await GenerarAsync();

        LeerZip().Values.Should().BeEquivalentTo("epi-general");
        _registro.Registrados.Should().ContainSingle().Which.Should().Be((general.Id, TipoAccesoDocumentoSensible.Apertura));
    }

    [Fact]
    public async Task La_copia_generada_para_otro_Cliente_empresarial_no_viaja_aunque_sea_la_mas_reciente()
    {
        var bueno = DocumentoDeTrabajador(_ana, _epi, Hoy.AddDays(-30), VigenciaDocumento.NoCaduca, "epi-de-este");
        var deOtro = DocumentoDeTrabajador(_ana, _epi, Hoy, VigenciaDocumento.NoCaduca, "epi-de-otro");
        GeneradoPara(CentroDeOtroCliente(), deOtro);

        await GenerarAsync();

        LeerZip().Values.Should().BeEquivalentTo("epi-de-este");
        _registro.Registrados.Should().ContainSingle().Which.Should().Be((bueno.Id, TipoAccesoDocumentoSensible.Apertura));
        _conversacion.Mensajes.Single().CuerpoHtml.Should().NotContain("falta la copia", "la de este Cliente empresarial sí va");
        (await CrearServicio().LoQueNoViajaraAsync(_visita.Id)).HechosParaOtroCliente.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_solo_hay_copia_generada_para_otro_Cliente_empresarial_no_viaja_y_se_dice()
    {
        var delTrabajador = DocumentoDeTrabajador(_ana, _epi, Hoy, VigenciaDocumento.NoCaduca, "epi-de-otro");
        DocumentoDeEmpresa(_seguro, Hoy, VigenciaDocumento.NoCaduca, "seguro-de-otro");
        var deLaEmpresa = _documentos.ListaDocumentos[^1];
        DocumentoDeTrabajador(_luis, _epi, Hoy, VigenciaDocumento.NoCaduca, "epi-luis");
        var otro = CentroDeOtroCliente();
        GeneradoPara(otro, delTrabajador);
        GeneradoPara(otro, deLaEmpresa);
        DocumentoFueraDelPaquete[] esperado = [new(_epi.Nombre, "Ana Garcia"), new(_seguro.Nombre, _empresa.RazonSocial)];

        await GenerarAsync();

        LeerZip().Values.Should().BeEquivalentTo("epi-luis");
        _conversacion.Mensajes.Single().CuerpoHtml.Should().Contain("falta la copia hecha para este centro")
            .And.Contain("Entrega de EPI - Ana Garcia").And.Contain("Seguro RC - Contratista Demo SL");
        (await ConstruirAsync())!.Fuera.HechosParaOtroCliente.Should().BeEquivalentTo(esperado);
        (await CrearServicio().LoQueNoViajaraAsync(_visita.Id)).HechosParaOtroCliente.Should().BeEquivalentTo(esperado);
    }

    /// <summary>Con la única copia hecha para otro no queda nada que enviar: ni paquete ni correo automático.</summary>
    [Fact]
    public async Task Si_todo_lo_que_hay_se_genero_para_otro_Cliente_empresarial_no_se_arma_el_paquete()
    {
        GeneradoPara(CentroDeOtroCliente(), DocumentoDeTrabajador(_ana, _epi, Hoy, VigenciaDocumento.NoCaduca, "epi-de-otro"));

        await GenerarAsync();

        _conversacion.Mensajes.Should().BeEmpty();
        _registro.Registrados.Should().BeEmpty();
        (await CrearServicio().LoQueNoViajaraAsync(_visita.Id)).HechosParaOtroCliente.Should().ContainSingle();
    }

    [Fact]
    public async Task Lo_generado_para_el_mismo_Cliente_empresarial_o_sin_Centro_viaja()
    {
        var hermano = new Centro(_centro.ClienteId, _empresa.Id, "Nave Sur");
        _centros.ListaCentros.Add(hermano);
        GeneradoPara(_centro, DocumentoDeTrabajador(_ana, _epi, Hoy, VigenciaDocumento.NoCaduca, "de-este-centro"));
        GeneradoPara(hermano, DocumentoDeTrabajador(_luis, _epi, Hoy, VigenciaDocumento.NoCaduca, "de-otro-centro-suyo"));
        GeneradoPara(null, DocumentoDeTrabajador(_ana, _formacion, Hoy, VigenciaDocumento.NoCaduca, "sin-centro"),
            _plantillas.AgregarExterna([FuenteDatoPlantilla.CentroNombre]));

        await GenerarAsync();

        LeerZip().Values.Should().BeEquivalentTo("de-este-centro", "de-otro-centro-suyo", "sin-centro");
    }

    /// <summary>Un Centro eliminado o ilegible no permite saber de quién era: se trata como de otro.</summary>
    [Fact]
    public async Task Lo_generado_para_un_Centro_que_no_se_puede_leer_no_viaja()
    {
        var eliminado = new Centro(_centro.ClienteId, _empresa.Id, "Nave cerrada");
        GeneradoPara(eliminado, DocumentoDeTrabajador(_ana, _epi, Hoy, VigenciaDocumento.NoCaduca, "de-centro-eliminado"));
        DocumentoDeTrabajador(_luis, _epi, Hoy, VigenciaDocumento.NoCaduca, "epi-luis");

        await GenerarAsync();

        LeerZip().Values.Should().BeEquivalentTo("epi-luis");
    }

    private Centro CentroDeOtroCliente()
    {
        var centro = new Centro(Guid.NewGuid(), _empresa.Id, "Planta de otro");
        _centros.ListaCentros.Add(centro);
        return centro;
    }

    /// <summary>Se generó con el Centro de otro para que saliera la razón social de la Empresa: no lleva nada de su Cliente empresarial.</summary>
    [Fact]
    public async Task Lo_generado_con_el_Centro_de_otro_y_sin_datos_suyos_vale_para_todos_y_viaja()
    {
        GeneradoPara(CentroDeOtroCliente(), DocumentoDeTrabajador(_ana, _epi, Hoy, VigenciaDocumento.NoCaduca, "epi-para-todos"),
            _plantillas.AgregarExterna([FuenteDatoPlantilla.TrabajadorDni, FuenteDatoPlantilla.EmpresaRazonSocial]));

        await GenerarAsync();

        LeerZip().Values.Should().BeEquivalentTo("epi-para-todos");
        (await CrearServicio().LoQueNoViajaraAsync(_visita.Id)).HechosParaOtroCliente.Should().BeEmpty();
    }

    private void GeneradoPara(Centro? centro, Documento documento, Guid? versionId = null) =>
        _plantillas.ListaDocumentosGenerados.Add(new DocumentoGenerado(
            versionId ?? Guid.NewGuid(), documento.Id, "{}", Guid.NewGuid(), DateTime.UtcNow, documento.TrabajadorId, documento.EmpresaId ?? centro?.EmpresaId, centro?.Id));

    [Fact]
    public async Task Sin_conversacion_no_se_arma_el_paquete_ni_se_registran_accesos()
    {
        DocumentoDeTrabajador(_ana, _epi, Hoy, VigenciaDocumento.NoCaduca, "documento");
        _conversaciones.Conversaciones.Clear();

        await GenerarAsync();

        _registro.Registrados.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_la_conversacion_desaparece_mientras_se_arma_el_paquete_queda_avisado()
    {
        DocumentoDeTrabajador(_ana, _epi, Hoy, VigenciaDocumento.NoCaduca, "documento");
        _conversaciones.AlReleer = _ => _conversaciones.Conversaciones.Clear();

        await GenerarAsync();

        _conversacion.Mensajes.Should().BeEmpty();
        ComprobarQueNoSeAdjunto("no existe");
    }

    [Fact]
    public async Task La_Visita_ya_cancelada_no_abre_documentos_para_el_adjunto_automatico()
    {
        SembrarDocumento();
        _visita.Cancelar(DateTime.UtcNow, null);

        await GenerarAsync();

        _registro.Registrados.Should().BeEmpty();
        _conversacion.Mensajes.Should().BeEmpty();
        _almacenamiento.ArchivosGuardados.Should().Be(1);
    }

    [Fact]
    public async Task Cancelar_al_releer_la_conversacion_descarta_el_zip_automatico_ya_guardado()
    {
        SembrarDocumento();
        _conversaciones.AlReleer = _ => _visita.Cancelar(DateTime.UtcNow, null);

        await GenerarAsync();

        ComprobarQueNoSeAdjunto("cancelada");
    }

    [Fact]
    public async Task El_paquete_se_adjunta_en_un_unico_mensaje_saliente_y_se_guarda_una_vez()
    {
        SembrarDocumento();

        await GenerarAsync();

        _conversacion.Mensajes.Should().ContainSingle().Which.Direccion.Should().Be(DireccionMensaje.Saliente);
        _unitOfWork.VecesGuardado.Should().Be(1);
        _almacenamiento.ArchivosGuardados.Should().Be(2, "el documento de origen y el zip");
        _logger.Entradas.Should().BeEmpty();
    }

    public enum RechazoPrevio { FueraDeAlcance, Absorbida, VinculadaYReabierta, ConCambiosPendientes, TenantSoloInbound }

    [Theory]
    [InlineData(RechazoPrevio.FueraDeAlcance, "fuera del alcance")]
    [InlineData(RechazoPrevio.Absorbida, "se vinculó a otra")]
    [InlineData(RechazoPrevio.ConCambiosPendientes, "cambios sin guardar")]
    [InlineData(RechazoPrevio.TenantSoloInbound, "fuera del alcance")]
    [InlineData(RechazoPrevio.VinculadaYReabierta, "se vinculó a otra")]
    public async Task Si_se_rechaza_antes_de_armar_no_se_registra_ningun_acceso_ni_se_guarda_el_zip(RechazoPrevio caso, string motivo)
    {
        SembrarDocumento();
        Aplicar(caso);

        await GenerarAsync();

        ComprobarQueNoSeAdjunto(motivo);
        _registro.Registrados.Should().BeEmpty();
    }

    [Theory]
    [InlineData(RechazoPrevio.FueraDeAlcance, "fuera del alcance")]
    [InlineData(RechazoPrevio.Absorbida, "se vinculó a otra")]
    [InlineData(RechazoPrevio.ConCambiosPendientes, "cambios sin guardar")]
    [InlineData(RechazoPrevio.TenantSoloInbound, "fuera del alcance")]
    [InlineData(RechazoPrevio.VinculadaYReabierta, "se vinculó a otra")]
    public async Task Si_deja_de_poderse_mientras_se_arma_no_se_adjunta_y_se_elimina_el_zip(RechazoPrevio caso, string motivo)
    {
        SembrarDocumento();
        _conversaciones.AlReleer = _ => Aplicar(caso);

        await GenerarAsync();

        ComprobarQueNoSeAdjunto(motivo);
        _registro.Registrados.Should().ContainSingle("control: el paquete sí se armó");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Si_cambia_la_conexion_no_se_adjunta_aunque_siga_siendo_visible(int cambiaAlLeerElAncla)
    {
        // En la segunda lectura del ancla la conversación ya se había releído: lo releído tampoco vale.
        SembrarDocumento();
        _conversacion.AsociarConexion(Guid.NewGuid(), "hilo-1");
        var movida = new Conversacion("Solicitud de visita", ClienteEmpresarial);
        movida.AsociarConexion(Guid.NewGuid(), "hilo-2");
        if (cambiaAlLeerElAncla == 1)
            _conversaciones.AlReleer = _ => _conversaciones.DejarDesfasada(_conversacion, movida);
        else
            _conversaciones.AlLeerAncla = n => { if (n == 2) _conversaciones.DejarDesfasada(_conversacion, movida); };

        await GenerarAsync();

        ComprobarQueNoSeAdjunto("de conexión");
        movida.Mensajes.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_la_instancia_releida_no_es_la_autorizada_no_se_adjunta_aunque_lo_guardado_vuelva_a_serlo()
    {
        // La mueven justo antes de releerla y la devuelven antes de leer el ancla: el ancla coincide, pero se guardaría lo releído.
        SembrarDocumento();
        var movida = new Conversacion("Solicitud de visita", ClienteEmpresarial);
        movida.AsociarConexion(Guid.NewGuid(), "hilo-2");
        _conversaciones.AlReleer = _ => _conversaciones.DejarDesfasada(_conversacion, movida);
        _conversaciones.AlLeerAncla = n =>
        {
            if (n != 2) return;
            _conversaciones.Conversaciones.Remove(movida);
            _conversaciones.Conversaciones.Add(_conversacion);
        };

        await GenerarAsync();

        _conversaciones.VecesLeidaAncla.Should().Be(2, "control: el ancla se leyó después de releer la conversación");
        ComprobarQueNoSeAdjunto("de conexión");
        movida.Mensajes.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_cambia_de_la_Empresa_a_un_Cliente_empresarial_visible_no_se_adjunta()
    {
        SembrarDocumento();
        var empresaId = Guid.NewGuid();
        var deEmpresa = new Conversacion("Solicitud de visita", empresaId: empresaId);
        _conversaciones.DejarDesfasada(_conversacion, deEmpresa);
        _alcance.Sustituir(new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, clienteIdsVisibles: [ClienteEmpresarial], empresaIdsVisibles: [empresaId], empresaIdsParaGestion: [empresaId]));
        _conversaciones.AlReleer = _ => deEmpresa.AsignarCliente(ClienteEmpresarial);

        await GenerarAsync(DestinoPaqueteVisita.De(deEmpresa, _solicitud.Id));

        ComprobarQueNoSeAdjunto("cambió de Cliente empresarial");
        deEmpresa.Mensajes.Should().BeEmpty();
        _registro.Registrados.Should().ContainSingle("control: con la Empresa se autorizó y se armó");
    }

    public enum ParteDelDestino { ClienteEmpresarial, Empresa, Conexion }

    [Theory]
    [InlineData(ParteDelDestino.ClienteEmpresarial)]
    [InlineData(ParteDelDestino.Empresa)]
    [InlineData(ParteDelDestino.Conexion)]
    public async Task Si_lo_guardado_no_es_el_destino_autorizado_ni_se_arma_aunque_sea_visible(ParteDelDestino cambiada)
    {
        // Lo guardado lo alcanza quien crea la Visita, pero no es a quien se autorizó enviar el paquete.
        SembrarDocumento();
        var guardado = DestinoPaqueteVisita.De(_conversacion, _solicitud.Id);
        var autorizado = cambiada switch
        {
            ParteDelDestino.ClienteEmpresarial => guardado with { ClienteEmpresarialId = Guid.NewGuid() },
            ParteDelDestino.Empresa => guardado with { EmpresaId = Guid.NewGuid() },
            _ => guardado with { ConexionIntegracionId = Guid.NewGuid() },
        };

        await GenerarAsync(autorizado);

        ComprobarQueNoSeAdjunto("desde que se autorizó");
        _registro.Registrados.Should().BeEmpty("sin armar el paquete no se accede a ningún documento sensible");
    }

    [Fact]
    public async Task Si_no_se_puede_volver_a_decidir_se_elimina_el_zip_y_sale_el_error()
    {
        SembrarDocumento();
        _conversaciones.AlReleer = _ => throw new TimeoutException();

        await ((Func<Task>)GenerarAsync).Should().ThrowAsync<TimeoutException>();

        _almacenamiento.ArchivosGuardados.Should().Be(1);
        _unitOfWork.TokensDeGuardado.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public async Task Si_falla_el_guardado_el_zip_solo_se_elimina_cuando_su_mensaje_no_consta(bool consta, int archivos)
    {
        // Un guardado puede confirmarse en la base y aun así fallar para quien lo pidió.
        SembrarDocumento();
        _unitOfWork.ExcepcionAlGuardar = new TimeoutException();
        if (consta)
            _descarte.AlDescartar = () => _comunicaciones.ListaMensajes.AddRange(_conversacion.Mensajes);

        await ((Func<Task>)GenerarAsync).Should().ThrowAsync<TimeoutException>();

        _almacenamiento.ArchivosGuardados.Should().Be(archivos);
        _descarte.Veces.Should().Be(1, "el mensaje no puede quedar pendiente para otro guardado del circuito");
    }

    [Fact]
    public async Task Si_el_guardado_choca_pero_su_mensaje_ya_consta_no_se_reintenta_y_se_conserva_el_zip()
    {
        // Un choque se reintenta, salvo que el Mensaje conste: el segundo intento lo enviaría dos veces.
        SembrarDocumento();
        _unitOfWork.ExcepcionAlGuardar = new Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException();
        _descarte.AlDescartar = () => _comunicaciones.ListaMensajes.AddRange(_conversacion.Mensajes);

        await ((Func<Task>)GenerarAsync).Should().ThrowAsync<Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException>();

        _unitOfWork.TokensDeGuardado.Should().ContainSingle("un solo intento de guardar");
        _almacenamiento.ArchivosGuardados.Should().Be(2, "el documento de origen y el zip que ese mensaje necesita");
        _descarte.Veces.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Si_no_se_puede_comprobar_si_el_mensaje_consta_se_conserva_el_zip_y_no_se_reintenta(bool choca)
    {
        // Sin saber si el Mensaje se guardó: eliminar el zip podría dejarlo con un adjunto roto, y reintentar, enviarlo dos veces.
        SembrarDocumento();
        Exception alGuardar = choca ? new Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException() : new TimeoutException();
        _unitOfWork.ExcepcionAlGuardar = alGuardar;
        _descarte.AlDescartar = () => _comunicaciones.ExcepcionAlLeerMensajes = new IOException("detalle-interno");

        (await ((Func<Task>)GenerarAsync).Should().ThrowAsync<Exception>()).Which
            .Should().BeSameAs(alGuardar, "sale el fallo del guardado, no el de la comprobación");

        _unitOfWork.TokensDeGuardado.Should().ContainSingle("un solo intento de guardar");
        _almacenamiento.ArchivosGuardados.Should().Be(2, "el documento de origen y el zip que ese mensaje puede necesitar");
        _logger.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning).Which.Mensaje
            .Should().Contain("se conserva el zip").And.Contain(nameof(IOException)).And.NotContain("detalle-interno");
    }

    [Fact]
    public async Task Si_no_se_puede_eliminar_el_zip_queda_avisado_sin_su_clave_y_no_rompe_nada()
    {
        SembrarDocumento();
        _almacenamiento.ExcepcionAlEliminar = new IOException("clave-del-zip");
        _conversaciones.AlReleer = _ => _alcance.Revocar();

        await GenerarAsync();

        _conversacion.Mensajes.Should().BeEmpty();
        _logger.Entradas.Should().HaveCount(2).And.OnlyContain(e => e.Nivel == LogLevel.Warning && !e.Mensaje.Contains("clave-del-zip"));
        _logger.Entradas[1].Mensaje.Should().Contain(nameof(IOException));
    }

    [Fact]
    public async Task La_descarga_entrega_un_paquete_con_el_maximo_de_archivos()
    {
        SembrarTipos(ArmadoPaqueteDocumental.MaximoArchivos);
        _centros.ListaCanalesGestionDocumental.Add(CanalGestionDocumental.PorEmail(_centro.Id, "Acceso", "acceso@example.com", null));

        var resultado = await DescargarAsync(new AlcanceDatosServiceFalso(tieneAccesoTotal: true));

        resultado.EsExitoso.Should().BeTrue();
        LeerZip(resultado.Valor.Contenido).Should().HaveCount(ArmadoPaqueteDocumental.MaximoArchivos);
    }

    [Fact]
    public async Task La_descarga_responde_demasiado_grande_por_encima_del_maximo_de_archivos()
    {
        SembrarTipos(ArmadoPaqueteDocumental.MaximoArchivos + 1);
        _centros.ListaCanalesGestionDocumental.Add(CanalGestionDocumental.PorEmail(_centro.Id, "Acceso", "acceso@example.com", null));

        var resultado = await DescargarAsync(new AlcanceDatosServiceFalso(tieneAccesoTotal: true));

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Should().Be(ObtenerPaqueteDocumentalVisitaQueryHandler.DemasiadoGrande);
        resultado.Error.Mensaje.Should().Contain("200 archivos");
        _registro.Registrados.Should().BeEmpty("no se entregó ningún documento");
    }

    [Fact]
    public async Task La_descarga_responde_demasiado_pesado_por_encima_del_maximo_de_bytes()
    {
        SembrarDocumento();
        _centros.ListaCanalesGestionDocumental.Add(CanalGestionDocumental.PorEmail(_centro.Id, "Acceso", "acceso@example.com", null));
        _maximoBytesZip = 10;

        var resultado = await DescargarAsync(new AlcanceDatosServiceFalso(tieneAccesoTotal: true));

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Should().Be(ObtenerPaqueteDocumentalVisitaQueryHandler.DemasiadoPesado);
        resultado.Error.Mensaje.Should().Contain("200 MB");
        _registro.Registrados.Should().BeEmpty("no se entregó ningún documento");
    }

    [Fact]
    public void Los_topes_del_paquete_de_la_Visita_son_los_del_paquete_de_Empresa()
    {
        CrearServicio().MaximoBytesZip.Should().Be(PaqueteDocumentalEmpresaService.MaximoBytes).And.Be(200L * 1024 * 1024);
        ArmadoPaqueteDocumental.MaximoArchivos.Should().Be(IPaqueteDocumentalEmpresaService.MaximoArchivos).And.Be(200);
    }

    /// <summary>
    /// <c>CrearVisitaCommand</c> trata cualquier excepción de aquí como un fallo de armado: conserva la Visita y lo registra
    /// (<c>Los_tres_fallos_posteriores_al_alta_se_registran_con_el_id_de_visita</c>).
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_envio_automatico_no_adjunta_nada_por_encima_de_los_topes(bool porArchivos)
    {
        if (porArchivos) SembrarTipos(ArmadoPaqueteDocumental.MaximoArchivos + 1);
        else
        {
            SembrarDocumento();
            _maximoBytesZip = 10;
        }
        var archivosIniciales = _almacenamiento.ArchivosGuardados;

        var enviar = () => GenerarAsync();

        if (porArchivos) await enviar.Should().ThrowAsync<PaqueteDocumentalDemasiadoGrandeException>();
        else await enviar.Should().ThrowAsync<PaqueteDocumentalDemasiadoPesadoException>();
        _conversacion.Mensajes.Should().BeEmpty();
        _almacenamiento.ArchivosGuardados.Should().Be(archivosIniciales, "no se guarda ningún zip");
        _registro.Registrados.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    /// <summary>Un documento vigente de «Ana» por cada tipo: tantos archivos en el paquete como <paramref name="cantidad"/>.</summary>
    private void SembrarTipos(int cantidad)
    {
        for (var i = 1; i <= cantidad; i++)
        {
            var tipo = NuevoTipo($"Tipo {i:000}", AmbitoAplicacion.Trabajador);
            _tipos.ListaTiposDocumento.Add(tipo);
            DocumentoDeTrabajador(_ana, tipo, Hoy, VigenciaDocumento.NoCaduca, $"documento-{i}");
        }
    }

    private void SembrarDocumento() => DocumentoDeTrabajador(_ana, _epi, Hoy, VigenciaDocumento.NoCaduca, "documento");

    private void Aplicar(RechazoPrevio caso)
    {
        switch (caso)
        {
            case RechazoPrevio.FueraDeAlcance: _alcance.Revocar(); break;
            case RechazoPrevio.Absorbida: _conversaciones.Absorbidas.Add(_conversacion.Id); break;
            // Vuelve a tener un correo entrante, así que ya no consta como absorbida, pero la solicitud está en la otra.
            case RechazoPrevio.VinculadaYReabierta: _solicitud.ReasignarConversacion(Guid.NewGuid()); break;
            case RechazoPrevio.ConCambiosPendientes: _conversaciones.ConCambiosPendientes.Add(_conversacion.Id); break;
            case RechazoPrevio.TenantSoloInbound: _tenantSoloInbound = true; break;
        }
    }

    private void ComprobarQueNoSeAdjunto(string motivo)
    {
        _conversacion.Mensajes.Should().BeEmpty();
        _almacenamiento.ArchivosGuardados.Should().Be(1, "solo queda el documento de origen, no el zip");
        _unitOfWork.VecesGuardado.Should().Be(0);
        _logger.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning).Which.Mensaje
            .Should().Contain(_conversacion.Id.ToString()).And.Contain(motivo);
    }

    private PaqueteDocumentalVisitaService CrearServicio() =>
        new(_visitas, _centros, _documentos, _tipos, _empresas, _trabajadores, _plantillas, _conversaciones, _almacenamiento, _registro,
            _alcance, MemoriasDePrueba.Crear(_alcance, cierraPorSoloInbound: () => _tenantSoloInbound), _comunicaciones, _unitOfWork,
            _descarte, new TransaccionDeComandoFalsa(), _logger)
        {
            MaximoBytesZip = _maximoBytesZip,
        };

    private Task<PaqueteDocumentalZip?> ConstruirAsync() => CrearServicio().ConstruirAsync(_visita.Id);

    private Task<Result<PaqueteDocumentalDescargaDto>> DescargarAsync(AlcanceDatosServiceFalso alcance, bool paraDescargar = false,
        ObtenerPaqueteDocumentalVisitaQuery? consulta = null)
    {
        var handler = new ObtenerPaqueteDocumentalVisitaQueryHandler(
            _visitas, _centros, alcance, CrearServicio(),
            new CurrentUserServiceFalso(Guid.NewGuid(), "GestorCae"), new SesionPrivilegiadaAusente());
        return handler.Handle(consulta ?? new ObtenerPaqueteDocumentalVisitaQuery(_visita.Id, paraDescargar), CancellationToken.None);
    }

    private static Dictionary<string, string> LeerZip(byte[] contenido)
    {
        using var zip = new ZipArchive(new MemoryStream(contenido), ZipArchiveMode.Read);
        return zip.Entries.ToDictionary(e => e.FullName, e =>
        {
            using var lector = new StreamReader(e.Open());
            return lector.ReadToEnd();
        });
    }

    [Theory]
    [InlineData("<script>alert(\"x\")</script> & 'Norte'", "&lt;script&gt;alert(&quot;x&quot;)&lt;/script&gt; &amp; &#39;Norte&#39;")]
    // El nombre se guarda tal cual lo escribió el usuario: un literal «&amp;» se codifica una vez, sin decodificarlo antes.
    [InlineData("R&amp;D", "R&amp;amp;D")]
    public async Task Codifica_el_nombre_del_centro_en_el_correo_una_sola_vez(string nombre, string codificado)
    {
        _centro.Actualizar(nombre, null, null, null, null);
        DocumentoDeTrabajador(_ana, _epi, Hoy, VigenciaDocumento.NoCaduca, "documento");

        await GenerarAsync();

        _conversacion.Mensajes.Should().ContainSingle().Which.CuerpoHtml
            .Should().Contain($"<strong>{codificado}</strong>").And.NotContain("<script>");
    }
    private Task GenerarAsync() => GenerarAsync(DestinoPaqueteVisita.De(_conversacion, _solicitud.Id));

    private Task GenerarAsync(DestinoPaqueteVisita destino) => CrearServicio().GenerarYEnviarAsync(_visita.Id, destino);

    /// <summary>Nombre de entrada → contenido del archivo original, para saber QUÉ copia viajó.</summary>
    private Dictionary<string, string> LeerZip()
    {
        var mensaje = _conversacion.Mensajes.Should().ContainSingle("el paquete se adjunta en un único mensaje").Subject;
        var adjunto = mensaje.Adjuntos.Should().ContainSingle().Subject;

        using var flujo = _almacenamiento.AbrirAsync(adjunto.ArchivoUrl).GetAwaiter().GetResult();
        using var zip = new ZipArchive(flujo, ZipArchiveMode.Read);

        return zip.Entries.ToDictionary(e => e.FullName, e =>
        {
            using var lector = new StreamReader(e.Open());
            return lector.ReadToEnd();
        });
    }

    private Documento DocumentoDeTrabajador(
        Trabajador trabajador, TipoDocumento tipo, DateOnly emision, VigenciaDocumento vigencia, string contenido, bool archivoInexistente = false)
    {
        var documento = Documento.DeTrabajador(
            trabajador.Id, tipo.Id, emision, vigencia, archivoInexistente ? "no-existe-en-almacenamiento.pdf" : Guardar(contenido));
        _documentos.ListaDocumentos.Add(documento);
        return documento;
    }

    private void DocumentoDeEmpresa(TipoDocumento tipo, DateOnly emision, VigenciaDocumento vigencia, string contenido) =>
        _documentos.ListaDocumentos.Add(Documento.DeEmpresa(_empresa.Id, tipo.Id, emision, vigencia, Guardar(contenido)));

    private string Guardar(string contenido) =>
        _almacenamiento.GuardarAsync(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(contenido)), "doc.pdf").GetAwaiter().GetResult();

    private static TipoDocumento NuevoTipo(string nombre, AmbitoAplicacion ambito) =>
        new(nombre, vigenciaMeses: null, aplicaVencimientoAutomatico: false, orden: 1, ambito);

    private sealed class VisitasQueryContextFalso : IVisitasQueryContext
    {
        public List<Visita> ListaVisitas { get; } = [];
        public List<VisitaTrabajador> ListaVisitasTrabajadores { get; } = [];

        public IQueryable<Visita> Visitas => new TestAsyncQueryable<Visita>(ListaVisitas.AsQueryable());
        public IQueryable<VisitaTrabajador> VisitasTrabajadores => new TestAsyncQueryable<VisitaTrabajador>(ListaVisitasTrabajadores.AsQueryable());
    }

    private sealed class DescarteConGancho : IDescarteCambiosPendientes
    {
        public int Veces { get; private set; }
        public Action? AlDescartar { get; set; }

        public void DescartarCambiosPendientes()
        {
            Veces++;
            AlDescartar?.Invoke();
        }
    }

    private sealed class LoggerCaptura : ILogger<PaqueteDocumentalVisitaService>
    {
        public List<(LogLevel Nivel, string Mensaje)> Entradas { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entradas.Add((logLevel, formatter(state, exception) + (exception is null ? string.Empty : " " + exception)));
    }
}
