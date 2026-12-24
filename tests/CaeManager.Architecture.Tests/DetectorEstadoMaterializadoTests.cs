using System.Reflection;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.EstadoMaterializado;
using FluentAssertions;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Trinquetes del detector de cambios del estado materializado (diseño del estado materializado, § 4.3 y § 8). El detector
/// es un interceptor de todo <c>CaeManagerDbContext</c>, así que ningún guardado por el <c>ChangeTracker</c> se lo salta;
/// estos tests cierran las tres puertas que quedan: una entidad nueva que es entrada del cálculo y nadie añade al inventario,
/// una transacción explícita nueva que no recalcula antes de confirmar, y una escritura masiva fuera del <c>ChangeTracker</c>.
/// </summary>
public class DetectorEstadoMaterializadoTests
{
    /// <summary>Propiedades que apuntan a una entrada del cálculo: una entidad con alguna es candidata a disparador.</summary>
    private static readonly string[] LlavesDeEntrada =
    [
        "CentroId", "TrabajadorId", "EmpresaId", "SubcontrataId", "TipoDocumentoId", "DocumentoId",
        "CanalGestionDocumentalId", "ProyectoId", "ClienteEmpresarialId",
    ];

    /// <summary>
    /// Entidades con <c>TenantId</c> que apuntan a una entrada del cálculo pero no entran en él (diseño § 8, «no entran»).
    /// Añadir una aquí es afirmar que ningún cambio suyo mueve el estado de un Centro, Trabajador, Empresa o par.
    /// </summary>
    private static readonly HashSet<string> NoEntran = new(StringComparer.Ordinal)
    {
        // Registro de llamadas a plataformas CAE de terceros: el cálculo no lo lee.
        "CaeManager.Domain.Integraciones.UsoConexionPlataformaCae",

        // IN-20a: es el propio estado de cumplimiento materializado de Inbound (la salida del cálculo), no una entrada.
        "CaeManager.Domain.Inbound.Cumplimiento.EstadoCumplimientoInbound",

        // Registro de solicitudes de derechos del interesado (#2002): apunta al Trabajador solo para identificar al
        // interesado; el cálculo no la lee y ningún paso suyo cambia la acreditación del Trabajador.
        "CaeManager.Domain.DerechosInteresado.SolicitudDerechoInteresado",

        // Ninguna la leen los servicios del cálculo (RecalculoEstadoMaterializadoService, CalculoEstadoCentroService,
        // EvaluacionDeAccesoPorCentroService, CalculoEstadoDocumentalService): auditoría, autorizaciones de lectura,
        // comunicaciones, contactos, contratos de acceso, firma, revisión y caché de IA, credenciales y accesos a
        // plataformas, catálogos de Delegación y Oficio, evidencias Inbound, Gestiones, incidencias, plantillas,
        // reclamaciones, verificaciones, detecciones, vehículos y visitas. Si alguna pasa a leerse, sale de aquí y entra
        // en InventarioDisparadoresEstado.
        "CaeManager.Domain.Auditoria.RegistroAccesoDocumentoSensible",
        // Equivalencias documentales (IN-07, ola 1): desde B-15a las lee ValoradorRequisitoInbound, que calcula la aptitud y el
        // informe de cumplimiento al leer y no materializa nada (como las evidencias Inbound de arriba); ningún servicio del cálculo materializado las lee
        // todavía. La ola que las consuma en la evaluación de cobertura la saca de aquí y la añade a InventarioDisparadoresEstado.
        "CaeManager.Domain.Inbound.Requisitos.EquivalenciaDocumental",
        // Ajustes por contrato y requisito (capa 5, B-15-esquema): desde B-15b los lee EvaluadorAptitudInbound, que calcula la
        // aptitud al leer y no materializa nada (como las equivalencias de arriba); ningún servicio del cálculo materializado los
        // lee. La ola que los consuma en la evaluación de cobertura los saca de aquí y los añade a InventarioDisparadoresEstado.
        "CaeManager.Domain.Inbound.Requisitos.AjusteRequisitoContrato",
        "CaeManager.Domain.Inbound.AutorizacionesLectura.AccesoLecturaInbound",
        "CaeManager.Domain.Inbound.AutorizacionesLectura.AutorizacionLecturaTrabajador",
        // B-09a2: qué Trabajadores del Tenant TEC puede leer un Tenant TCE por un contrato de acceso. La lee la lectura
        // entre Tenants (app_inbound_documentos_del_contrato), no el cálculo del estado documental.
        "CaeManager.Domain.Inbound.ConsentimientoLectura.AsignacionTrabajadorContratoAcceso",
        "CaeManager.Domain.Blindaje42.SolicitudCertificacionTgss",
        "CaeManager.Domain.Comunicaciones.AdjuntoMensaje",
        "CaeManager.Domain.Comunicaciones.Conversacion",
        "CaeManager.Domain.Comunicaciones.DetalleSugerenciaGestionCorreo",
        "CaeManager.Domain.Comunicaciones.SolicitudPrioridadDocumento",
        "CaeManager.Domain.Comunicaciones.SugerenciaVisitaCorreo",
        "CaeManager.Domain.Contactos.ContactoAgenda",
        "CaeManager.Domain.Contactos.ContactoAgendaTipoDocumento",
        "CaeManager.Domain.Inbound.ContratosAcceso.ContratoAcceso",
        "CaeManager.Domain.Inbound.ContratosAcceso.ParticipacionContratoAcceso",
        // Centros de portería de una persona con el rol «Control de acceso» (AF-01): apunta al Centro solo para limitar qué
        // Centros abre la persona; el cálculo no la lee y asignar o retirar uno no cambia el estado de ningún Centro.
        "CaeManager.Domain.Inbound.ControlAcceso.UsuarioControlAccesoCentro",
        // Bitácora de acceso físico (AF-06): apunta al Centro para registrar dónde entró o salió alguien; el cálculo no la lee
        // y una entrada o una salida no cambia la acreditación de nadie.
        "CaeManager.Domain.Inbound.AccesoFisico.RegistroAcceso",
        // Solo sirve para encontrar y proponer un Centro: no entra en ningún estado.
        "CaeManager.Domain.Centros.CentroAlias",
        "CaeManager.Domain.Documentos.AprobacionDocumento",
        "CaeManager.Domain.Documentos.ConfiguracionIaDocumentoCliente",
        "CaeManager.Domain.Documentos.FirmaDigitalDocumento",
        "CaeManager.Domain.Documentos.FirmaEnCampoDocumento",
        "CaeManager.Domain.Documentos.RevisionIaDocumento",
        "CaeManager.Domain.Documentos.SelloEmpresa",
        "CaeManager.Domain.Documentos.TipoDocumentoAlias",
        "CaeManager.Domain.Documentos.VerificacionDocumentoOficial",
        "CaeManager.Domain.DocumentosIa.AuditoriaExtraccionIa",
        "CaeManager.Domain.DocumentosIa.ExtraccionIaCacheDocumento",
        "CaeManager.Domain.DocumentosIa.TrabajoAnalisisDocumento",
        "CaeManager.Domain.Empresas.AccesoPlataformaCaeEmpresa",
        "CaeManager.Domain.Empresas.CredencialAccesoEmpresa",
        "CaeManager.Domain.Empresas.DelegacionEmpresa",
        "CaeManager.Domain.Empresas.OficioEmpresa",
        "CaeManager.Domain.Empresas.PlataformaCaeClienteEmpresarial",
        "CaeManager.Domain.Inbound.EvidenciasInbound.EvidenciaInbound",
        // B-23 solo afecta a la cobertura de Inbound, calculada por el valorador de requisitos.
        // No modifica el estado materializado de documentos del Núcleo.
        "CaeManager.Domain.Inbound.EvidenciasInbound.RevalidacionRequisitoInbound",
        // B-22: veredicto previo a la copia. Apunta al tipo de documento elegido por el Gestor CAE; no tiene efectos en su
        // ventana de Deshacer, y al materializarse deja una EvidenciaInbound, que es lo que lee la aptitud. El cálculo no lo lee.
        "CaeManager.Domain.Inbound.EvidenciasInbound.VeredictoInbound",
        // B-26 compara la propuesta con el veredicto humano. Ninguna observación resuelve un requisito ni da aptitud.
        "CaeManager.Domain.Inbound.EvidenciasInbound.ObservacionSombraInbound",
        // B-30 solo ofrece la plantilla para preparar el original. Publicar o retirar un PDF no acredita el requisito.
        // IN-26. Matriz informativa de coordinación preventiva sin efecto sobre la aptitud.
        // IN-26. La planificación no acredita presencia ni concede acceso.
        "CaeManager.Domain.Inbound.CoordinacionPreventiva.TrabajoProgramadoCentro",
        "CaeManager.Domain.Inbound.CoordinacionPreventiva.ZonaTrabajoCentro",
        "CaeManager.Domain.Inbound.CoordinacionPreventiva.PropuestaAvisoSuceso",
        "CaeManager.Domain.Inbound.CoordinacionPreventiva.SucesoPreventivoCentro",
        // Decisión humana de una franja. Nunca materializa la Aptitud ni da entrada.
        "CaeManager.Domain.Inbound.AccesoFisico.SolicitudExcepcionAcceso",
        "CaeManager.Domain.Inbound.CoordinacionPreventiva.SolicitudPermisoTrabajoCentro",
        "CaeManager.Domain.Inbound.CoordinacionPreventiva.MedidaCorrectoraCentro",
        "CaeManager.Domain.Inbound.CoordinacionPreventiva.MedidaConcurrenciaCentro",
        "CaeManager.Domain.Inbound.CoordinacionPreventiva.MatrizConcurrenciaCentro",
        "CaeManager.Domain.Inbound.CoordinacionPreventiva.ReglaDocumentalPermisoCentro",
        "CaeManager.Domain.Inbound.FormulariosCentro.PublicacionFormularioCentro",
        // Copia sin firma del Tenant TEC. Nunca acredita el cumplimiento de un requisito.
        // Una propuesta local no da de alta Participaciones ni cambia requisitos o aptitud.
        "CaeManager.Domain.Inbound.ConsentimientoLectura.PropuestaSubcontratacionTec",
        "CaeManager.Domain.Inbound.FormulariosCentro.GeneracionFormularioCentroTec",
        // B-21b: índice de documentos por validar del Tenant TCE. Apunta al tipo de documento solo para cruzar el requisito
        // en el selector de reclamación (IN-D7); el cálculo del estado documental no lo lee.
        "CaeManager.Domain.Inbound.PendientesValidacion.PendienteValidacionInbound",
        "CaeManager.Domain.Inbound.PerfilesTrabajador.PerfilTrabajador", // IN-43a2: el cálculo aún no consume el perfil.
        // B-29: Información del Centro del Tenant TCE y sus versiones. Apuntan al Centro para decir qué Centro entrega la
        // información, y la versión a su documento de Información del Centro (no a un Documento acreditativo); el cálculo del
        // estado documental no las lee. El acuse no bloquea todavía nada (CA-8 e IN-24 quedan fuera de B-29).
        // IN-25. Configurar el cuestionario no acredita al Trabajador ni modifica su aptitud.
        "CaeManager.Domain.Inbound.InformacionCentro.CuestionarioInduccionCentro",
        "CaeManager.Domain.Inbound.InformacionCentro.DocumentoInformacionCentro",
        "CaeManager.Domain.Inbound.InformacionCentro.VersionInformacionCentro",
        "CaeManager.Domain.Inbound.Configuracion.ReglaAvisoCentroInbound", // B-31: delimita avisos, sin efecto en el estado documental.
        // Puestos de un Cliente empresarial: solo se configuran y ningún cálculo los lee. Si el estado de un Trabajador pasa a
        // depender de su puesto, salen de aquí y entran en InventarioDisparadoresEstado.
        "CaeManager.Domain.Inbound.Puestos.DocumentoPuestoClienteEmpresarial",
        "CaeManager.Domain.Inbound.Puestos.HabilitacionPuestoClienteEmpresarial",
        "CaeManager.Domain.Inbound.Puestos.PuestoClienteEmpresarial",
        // Plantillas de requisitos del Tenant TCE (B-14): hoy solo se configuran; el cálculo no las lee. Cuando el
        // estado de un contrato de acceso dependa de ellas, salen de aquí y entran en InventarioDisparadoresEstado.
        "CaeManager.Domain.Inbound.Requisitos.PlantillaRequisitos",
        "CaeManager.Domain.Inbound.Requisitos.RequisitoPlantilla",
        "CaeManager.Domain.Gestiones.Gestion",
        // La Gestión automática solo agrupa acreditaciones ya existentes; su estado se deriva de ellas, no al revés.
        "CaeManager.Domain.Gestiones.GestionAutomatica",
        "CaeManager.Domain.Incidencias.Incidencia",
        "CaeManager.Domain.Plantillas.DocumentoGenerado",
        "CaeManager.Domain.Plantillas.ItemGeneracionDocumento",
        "CaeManager.Domain.Plantillas.PlantillaDocumento",
        "CaeManager.Domain.Proyectos.PlantillaRequisitosEventoTipo",
        "CaeManager.Domain.Reclamaciones.ReclamacionDocumental",
        "CaeManager.Domain.Reclamaciones.ReclamacionDocumentalDocumento",
        // Lista de Documentos propuestos por una solicitud de purga (R4): solo la lee la ejecución de la purga; el
        // cálculo no la lee.
        "CaeManager.Domain.Retencion.DocumentoPropuestoPurga",
        "CaeManager.Domain.Subcontratas.CredencialAccesoSubcontrata",
        "CaeManager.Domain.Subcontratas.VerificacionExternaSubcontrata",
        "CaeManager.Domain.Trabajadores.DeteccionTrabajador",
        "CaeManager.Domain.Vehiculos.Vehiculo",
        "CaeManager.Domain.Vehiculos.VehiculoTrabajador",
        "CaeManager.Domain.Visitas.Visita",
        "CaeManager.Domain.Visitas.VisitaTrabajador",
    };

    [Fact]
    public void Toda_entidad_que_apunta_a_una_entrada_del_calculo_esta_inventariada_o_declarada_fuera()
    {
        var candidatas = typeof(EntidadConTenant).Assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(EntidadConTenant).IsAssignableFrom(t))
            .Where(t => t.Namespace != "CaeManager.Domain.EstadoMaterializado")
            .Where(t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance).Any(p => LlavesDeEntrada.Contains(p.Name)))
            .ToList();
        candidatas.Should().NotBeEmpty("si no encuentra ninguna, el instrumento está roto");

        var sinClasificar = candidatas
            .Where(t => !InventarioDisparadoresEstado.Entradas.ContainsKey(t) && !NoEntran.Contains(t.FullName!))
            .Select(t => t.FullName!)
            .Order()
            .ToList();

        string.Join(", ", sinClasificar).Should().BeEmpty(
            "una entidad que apunta a Centro, Trabajador, Empresa, Tipo o documento entra en InventarioDisparadoresEstado " +
            "(con sus raíces) o en NoEntran (con la razón): si no, sus cambios se saltan el recálculo");
    }

    [Fact]
    public void El_inventario_no_declara_fuera_lo_que_trata_como_entrada()
    {
        InventarioDisparadoresEstado.Entradas.Keys.Select(t => t.FullName!).Intersect(NoEntran).Should().BeEmpty();
        InventarioDisparadoresEstado.Entradas.Keys.Should().OnlyContain(t => typeof(EntidadConTenant).IsAssignableFrom(t));
        NoEntran.Where(n => typeof(EntidadConTenant).Assembly.GetType(n) is null).Should().BeEmpty(
            "un nombre que ya no existe en el dominio no protege nada");
    }

    /// <summary>
    /// Una transacción explícita nueva no pasaría por el recálculo antes de confirmar: los guardados que hiciera dentro se
    /// quedarían acumulados. Las que hay recalculan (las dos envolturas) o no escriben entradas del cálculo.
    /// </summary>
    [Fact]
    public void Ninguna_transaccion_explicita_fuera_de_las_envolturas()
    {
        var permitidas = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "TransaccionDeComando.cs",                 // envoltura: recalcula antes del COMMIT
            "TransaccionDocumentoBloqueado.cs",        // envoltura de los comandos de Documento: recalcula antes del COMMIT
            "EscritorEstadoMaterializado.cs",          // escribe el propio estado
            "RecalculoEstadoEnLinea.cs",               // transacción propia del recálculo tras un guardado suelto
            "ProcesadorColaEstadoMaterializado.cs",    // una transacción por pasada de la cola; solo escribe el propio estado y la cola
            "CambioDeDiaEstadoMaterializado.cs",       // cotejo nocturno: foto REPEATABLE READ de solo lectura, se deshace siempre
            "ExportacionCompletaTenant.cs",            // exportación de un Tenant: foto REPEATABLE READ de solo lectura, se deshace siempre
            "InstantaneaDeLectura.cs",                 // foto REPEATABLE READ de solo lectura (la base lo hace cumplir): no puede escribir entradas del cálculo
            "PilotoOutboundSeeder.cs",                 // siembra (en el arranque y en el modo CLI, dentro del ámbito «sin recálculo», que encola sus Tenants al cerrar)
            "ParticipanteTecDemoSeeder.cs",            // siembra del CIF del Tenant propietario de la demo Inbound (DN-1): las tres altas de CifsPropietarioTenant en una transacción; no toca entradas
            "TrabajoAnalisisDocumentoRepository.cs",   // reclama un trabajo de IA; no toca entradas
            "GeneradorExportacionCompletaHostedService.cs", // reclama una solicitud de exportación o la da por estancada (#2008) y abre la foto de solo lectura del núcleo; no toca entradas
            "EventoWebhookRepository.cs",              // registra un webhook; no toca entradas
            "DespachadorBandejaSalida.cs",             // reclama un lote de la bandeja de salida (IN-41b); no toca entradas. Cada suscriptor va por ITransaccionDeComando
            "EjecutorAvisosInternosInbound.cs",        // programa y entrega avisos internos (B-31), con un contexto nuevo por reintento; solo escribe reglas de serie, grupos de destino y avisos, no toca entradas
            "TransicionLineaBaseCompactada.cs",        // migraciones, conexión propia
            "ReparacionAdjuntosTemporales.cs",         // modo manual: solo cambia rutas de adjuntos, ninguna entrada del cálculo
            "LectorDocumentosInboundEnBase.cs",        // confirma juntos los lotes de una lectura entre Tenants: solo escribe su traza (AccesosLecturaInbound), ninguna entrada del cálculo
        };

        var fuera = FicherosDeSrc()
            .Where(f => File.ReadAllText(f).Contains("BeginTransaction", StringComparison.Ordinal))
            .Select(Path.GetFileName)
            .Where(n => !permitidas.Contains(n!))
            .ToList();

        fuera.Should().BeEmpty("una transacción explícita de un comando va por ITransaccionDeComando, que recalcula el estado antes de confirmar");
    }

    [Theory]
    [InlineData("CaeManager.Infrastructure/Persistence/TransaccionDeComando.cs")]
    [InlineData("CaeManager.Infrastructure/Persistence/Repositories/TransaccionDocumentoBloqueado.cs")]
    public void Las_envolturas_recalculan_antes_de_confirmar_y_descartan_al_deshacer(string fichero)
    {
        var texto = File.ReadAllText(Path.Combine(RaizDelRepositorio(), "src", fichero));
        var recalculo = texto.IndexOf("ProcesarAntesDeConfirmarAsync", StringComparison.Ordinal);
        var commit = texto.IndexOf("CommitAsync", StringComparison.Ordinal);

        recalculo.Should().BePositive("la envoltura recalcula lo detectado");
        recalculo.Should().BeLessThan(commit, "el recálculo va dentro de la transacción, antes de confirmarla");
        texto.Should().Contain(".Descartar(dbContext)", "lo detectado en una transacción deshecha no llegó a la base");
    }

    [Fact]
    public void El_detector_es_el_ultimo_interceptor_del_contexto()
    {
        var texto = File.ReadAllText(Path.Combine(RaizDelRepositorio(), "src", "CaeManager.Infrastructure", "Persistence", "ConfiguracionDeContexto.cs"));
        var detector = texto.IndexOf("DetectorCambiosEstadoInterceptor", StringComparison.Ordinal);

        detector.Should().BePositive("sin el interceptor ningún guardado recalcula");
        foreach (var otro in new[] { "AuditoriaInterceptor", "TenantSelladoInterceptor", "TenantRlsConnectionInterceptor", "ConcurrenciaOptimistaInterceptor" })
            texto.IndexOf(otro, StringComparison.Ordinal).Should().BeLessThan(detector,
                $"el detector recoge después de {otro}: el TenantId sellado es el que decide el Tenant de las raíces");
    }

    /// <summary>
    /// <c>ExecuteUpdate</c> y <c>ExecuteDelete</c> se saltan el <c>ChangeTracker</c> y, con él, el detector (diseño § 4.3).
    /// Solo en siembras y migraciones (que encolan el Tenant entero) y en sitios que no tocan entradas del cálculo.
    /// </summary>
    [Fact]
    public void Nadie_escribe_fuera_del_ChangeTracker_salvo_siembras_y_lo_que_no_es_entrada()
    {
        var permitidas = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ExportacionCompletaTenant.cs",            // exportación de un Tenant: foto REPEATABLE READ de solo lectura, se deshace siempre
            "PilotoOutboundSeeder.cs",       // siembra (en el arranque y en el modo CLI, dentro del ámbito «sin recálculo», que encola sus Tenants al cerrar)
            "RetiradaTenantDemoService.cs",  // tarifas, filtros y órdenes de cajas de otro Tenant; el Tenant se retira entero
            "AvatarDeCuentasIdentity.cs",    // avatar de la cuenta de Identity
            "RegistroSesionesUsuario.cs",    // revocación de sesiones de cookie (SesionesUsuario): idempotente con «RevocadaEnUtc IS NULL»; no es entrada del cálculo
            "ParametroSistemaRepository.cs", // solo GeneracionPoliticaExtension (#2294), que no es entrada del cálculo; los umbrales ámbar y rojo, que sí lo son, siguen por SaveChanges
            "ConfirmacionAsignacionesDemoSeeder.cs", // siembra: el estado de AsignacionesTrabajadorContratoAcceso, que no es entrada del cálculo (lista de arriba)
            "CaeManagerDbContext.PurgaPerfilesTrabajador.cs", // purga de Retención: borra los PerfilesTrabajador del lote anonimizado (IN-43a2); el perfil no es entrada del cálculo (lista de arriba)
            "ConversacionRepository.FechaUltimoMensaje.cs", // solo la fecha del último mensaje de una Conversacion y su versión, si la guardada es anterior; no es entrada del cálculo (lista de arriba)
            "ConversacionRepository.BloqueoDelTitular.cs", // bloquea una Conversacion y renueva su versión para que choque lo cargado antes, sin cambiar ningún otro dato; no es entrada del cálculo (lista de arriba)
            "EventoWebhookRepository.AplazarRecuperacion.cs", // solo la marca de inicio de un EventoWebhook que no se pudo recuperar por SaveChanges; no es entrada del cálculo
            "ProductoContratadoRepository.cs", // baja de la línea Inbound (ProductosContratados, plano comercial): el rol elevado no lee la fila entera; no es entrada del cálculo
        };

        var fuera = FicherosDeSrc()
            .Where(f => System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(f), @"\.Execute(Update|Delete)(Async)?\s*\("))
            .Select(Path.GetFileName)
            .Where(n => !permitidas.Contains(n!))
            .ToList();

        fuera.Should().BeEmpty("una escritura masiva sobre una entrada del cálculo dejaría el estado materializado sin recalcular");
    }

    private static IEnumerable<string> FicherosDeSrc() =>
        Directory.EnumerateFiles(Path.Combine(RaizDelRepositorio(), "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                        && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal));

    private static string RaizDelRepositorio()
    {
        var actual = new DirectoryInfo(AppContext.BaseDirectory);

        while (actual is not null && !File.Exists(Path.Combine(actual.FullName, "CaeManager.slnx")))
            actual = actual.Parent;

        return actual?.FullName ?? throw new InvalidOperationException(
            "No se encontró CaeManager.slnx subiendo desde " + AppContext.BaseDirectory +
            " — este test necesita el árbol fuente del repositorio.");
    }
}
