using System.Text.RegularExpressions;
using FluentAssertions;
using static CaeManager.Architecture.Tests.ReglasDeNegocioSinCopiasTests;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Inventario de por dónde salen Documentos, con lo que hace cada salida con los específicos (<c>Documento.Destinatario</c>), que se hicieron
/// para un Tenant TCE: da solo los generales, da también los específicos y por qué, o no lleva Documentos. Una salida nueva es roja hasta
/// que alguien la clasifica.
///
/// <para>
/// Completa a <c>ReglasDeNegocioSinCopiasTests</c>, que vigila quién LEE la tabla. Aquí se vigila lo que hay encima: quién reutiliza una
/// consulta que puede devolver específicos, qué rutas HTTP hay, quién abre un archivo guardado y quién lo adjunta a un correo. Un
/// trabajo en segundo plano no necesita lista propia: para sacar un Documento tiene que pasar por una de estas o por aquella.
/// </para>
/// </summary>
public class SalidasDeDocumentosTests
{
    // ---------- 1. Quién pide una consulta que puede devolver específicos ----------

    private static readonly Regex PatronConsultaConEspecificos = new(
        @"\bnew\s+(?:ObtenerDocumentosQuery|ObtenerDocumentoPorIdQuery|ObtenerFichaDocumento360Query|ObtenerEntidadesAsociadasDeDocumentosQuery"
        + @"|BuscarGlobalQuery|ListarDocumentosParaUnirQuery|UnirPdfQuery|ObtenerRevisionesIaPendientesQuery|ObtenerRevisionIaParaVisorQuery)\b"
        + @"|\.\s*DocumentosLegiblesAsync\s*\(|\bILectorDocumentosLegibles\s+\w",
        RegexOptions.Compiled);

    private static readonly Dictionary<string, int> QuienPideConsultasConEspecificos = new()
    {
        // --- Hacia un tercero: solo generales (lo exige La_API_publica_pide_solo_los_generales). ---
        ["src/CaeManager.Web/Api/V1/DocumentosApiEndpoints.cs"] = 2,

        // --- Pantallas del Tenant propietario: también los específicos, a quien opera desde el lado de gestión. ---
        ["src/CaeManager.Web/Components/Workspace/PestanaDocumentacion.razor"] = 1,
        ["src/CaeManager.Web/Features/BusquedaGlobal/BuscadorGlobal.razor.cs"] = 1,
        ["src/CaeManager.Web/Features/Documentos/Components/DocumentoWorkspacePanel.razor"] = 1,
        ["src/CaeManager.Web/Features/Documentos/Components/DrawerGestionDocumento.razor.cs"] = 1,
        ["src/CaeManager.Web/Features/Documentos/Components/FirmaEnCampoTab.razor.cs"] = 1,
        ["src/CaeManager.Web/Features/Documentos/Components/PastillaEntidadAsociadaDocumento.razor.cs"] = 1,
        ["src/CaeManager.Web/Features/Documentos/Pages/DocumentoDetalle.razor.cs"] = 1,
        ["src/CaeManager.Web/Features/Documentos/Pages/Documentos.razor.cs"] = 2,
        ["src/CaeManager.Web/Features/Subcontratas/Pages/SubcontrataDetalle.razor.cs"] = 1,
        ["src/CaeManager.Web/Features/Trabajadores/Pages/TrabajadorDetalle.razor.cs"] = 1,
        ["src/CaeManager.Application/Documentos/Queries/ObtenerFichaDocumento360/ObtenerFichaDocumento360Query.cs"] = 1,
        // Visor, visor de Revisión IA y Excel del listado, que dice cuál es específico.
        ["src/CaeManager.Web/Features/Documentos/DocumentosEndpoints.cs"] = 3,
        // Solo Administrador: el archivo que tenía antes un Documento.
        ["src/CaeManager.Web/Features/Auditoria/AuditoriaEndpoints.cs"] = 1,
        // La cola de Revisión IA, solo con los roles que la resuelven.
        ["src/CaeManager.Web/Features/Documentos/Components/RevisionIaTab.razor.cs"] = 1,
        ["src/CaeManager.Application/Bandeja/Queries/ObtenerBandejaGestor/ObtenerBandejaGestorQuery.cs"] = 1,
        ["src/CaeManager.Application/Bandeja/Queries/ObtenerMiTrabajoAgregado/ObtenerMiTrabajoAgregadoQuery.cs"] = 1,
        // Unir PDF: una persona elige cada archivo.
        ["src/CaeManager.Web/Features/HerramientasPdf/Pages/UnirPdf.razor.cs"] = 2,
        ["src/CaeManager.Application/HerramientasPdf/ListarDocumentosParaUnirQuery.cs"] = 1,
        ["src/CaeManager.Application/HerramientasPdf/UnirPdfQuery.cs"] = 1,
        // Citas y reparto de una conversación, y Documentos generados: con la puerta de lectura de quien mira.
        ["src/CaeManager.Application/Comunicaciones/Queries/ObtenerConversacionPorId/ObtenerConversacionPorIdQuery.cs"] = 1,
        ["src/CaeManager.Application/Comunicaciones/Queries/ObtenerRepartoAdjuntos/ObtenerRepartoAdjuntosQuery.cs"] = 1,
        ["src/CaeManager.Application/Plantillas/AlcanceDeDocumentosGenerados.cs"] = 1,

        // --- Sin específicos posibles: solo un Trabajador o una Empresa los tiene. ---
        ["src/CaeManager.Web/Features/Proyectos/Pages/DocumentacionFilaProyecto.razor"] = 1,
        ["src/CaeManager.Web/Features/Vehiculos/Pages/VehiculoDetalle.razor.cs"] = 1,

        // --- La propia puerta y su montaje. ---
        ["src/CaeManager.Application/Documentos/DocumentoAlcanceExtensions.cs"] = 1,
        ["src/CaeManager.Application/DependencyInjection/ApplicationServiceCollectionExtensions.cs"] = 2,
    };

    [Fact]
    public void Quien_reutiliza_una_consulta_que_puede_devolver_especificos_esta_clasificado()
    {
        Divergencias(QuienPideConsultasConEspecificos, ContarPorFichero(PatronConsultaConEspecificos)).Should().BeEmpty(
            "esa consulta puede devolver Documentos hechos para un Tenant TCE. Si la salida llega a un tercero, pide solo los generales " +
            "(`SoloGenerales: true`); si es una pantalla del Tenant propietario, se clasifica aquí");
    }

    [Fact]
    public void La_API_publica_pide_solo_los_generales()
    {
        static Dictionary<string, int> EnLaApi(string patron) => ContarPorFichero(new Regex(patron))
            .Where(x => x.Key.StartsWith("src/CaeManager.Web/Api/", StringComparison.Ordinal)).ToDictionary(x => x.Key, x => x.Value);

        var consultas = EnLaApi(PatronConsultaConEspecificos.ToString());
        consultas.Should().NotBeEmpty("si la API deja de usar estas consultas, esta prueba no vigila nada");
        Divergencias(consultas, EnLaApi(@"\bSoloGenerales:\s*true\b")).Should().BeEmpty(
            "quien recibe la respuesta es un tercero y el contrato no dice para quién se hizo cada Documento");
    }

    // ---------- 2. Rutas HTTP ----------

    private static readonly Regex PatronRuta = new(@"\.Map(?:Get|Post|Put|Patch|Delete|Methods)\s*\(\s*(?<ruta>[^,]+),", RegexOptions.Compiled);

    private static readonly string[] RutasSoloGenerales =
    [
        "DocumentosApiEndpoints.cs \"/documentos\"",
        "DocumentosApiEndpoints.cs \"/documentos/{id:guid}\"",
        // Estado documental y cumplimiento: se calculan con los generales.
        "TrabajadoresApiEndpoints.cs \"/trabajadores\"",
        "TrabajadoresApiEndpoints.cs \"/trabajadores/{id:guid}\"",
        "CentrosEndpoints.cs \"/centros/exportar.xlsx\"",
        "ClientesEndpoints.cs \"/clientes/exportar.xlsx\"",
        "EmpresasEndpoints.cs \"/empresas/exportar.xlsx\"",
        "ProyectosEndpoints.cs \"/proyectos/exportar.xlsx\"",
        "SubcontratasEndpoints.cs \"/subcontratas/exportar.xlsx\"",
        "TrabajadoresEndpoints.cs \"/trabajadores/exportar.xlsx\"",
        "VehiculosEndpoints.cs \"/vehiculos/exportar.xlsx\"",
        "VisitasEndpoints.cs \"/visitas/exportar.xlsx\"",
        // Informe de vigencia: sale también adjunto a un correo.
        "ReportesEndpoints.cs \"/vigencia.pdf\"",
        "ReportesEndpoints.cs \"/vigencia.xlsx\"",
        // Los dos paquetes documentales.
        "EmpresasEndpoints.cs \"/empresas/{id:guid}/paquete-documental.zip\"",
        "VisitasEndpoints.cs \"/visitas/{id:guid}/paquete-documental.zip\"",
        // Extensión: parte de una acreditación, y un específico no se acredita.
        "AcreditacionesPendientesEndpoints.cs \"/extension/acreditaciones-pendientes\"",
        "EntregaArchivoExtensionEndpoints.cs \"/extension/acreditaciones/{id:guid}/archivo\"",
        "EntregaArchivoExtensionEndpoints.cs \"/extension/acreditaciones/{id:guid}/entrega\"",
        "MarcarAcreditacionSubidaEndpoints.cs \"/extension/acreditaciones/{id:guid}/subida\"",
        "MarcarAcreditacionSubidaEndpoints.cs \"/extension/acreditaciones/{id:guid}/subida/deshacer\"",
    ];

    private static readonly string[] RutasTambienEspecificos =
    [
        // El Tenant propietario abre o exporta lo suyo; el rol Cliente, no. El Excel dice cuál es específico.
        "DocumentosEndpoints.cs \"/documentos/{id:guid}/archivo\"",
        "DocumentosEndpoints.cs \"/documentos/revision-ia/{revisionId:guid}/archivo\"",
        "DocumentosEndpoints.cs \"/documentos/exportar.xlsx\"",
        // Rastro de lo que se hizo, solo para el Administrador.
        "AuditoriaEndpoints.cs \"/auditoria/exportar.xlsx\"",
        "AuditoriaEndpoints.cs \"/auditoria/{id:guid}/archivo-anterior\"",
        // Cifras de Documentos subidos, sin ninguno dentro.
        "FacturacionEndpoints.cs \"/facturacion/resumen.xlsx\"",
        // El Tenant TCE abre lo que le entregaron: los generales y los suyos los separa la función de lectura de PostgreSQL.
        "ArchivoValidacionInboundEndpoints.cs Plantilla",
        "CopiaCertificadoAptitudEndpoints.cs Plantilla",
    ];

    private static readonly string[] RutasSinDocumentos =
    [
        "AsignacionesApiEndpoints.cs \"/asignaciones\"",
        "CentrosApiEndpoints.cs \"/centros\"",
        "CentrosApiEndpoints.cs \"/centros/{id:guid}\"",
        "ClientesApiEndpoints.cs \"/clientes\"",
        "ClientesApiEndpoints.cs \"/clientes/{id:guid}\"",
        "TokenIntegracionEndpoints.cs \"/api/v1/token\"",
        "WebhookMicrosoft365Endpoints.cs \"/{conexionId:guid}\"",
        "WebhookStripeEndpoints.cs \"/\"",
        "WebhookWhatsAppEndpoints.cs \"/\"",
        "IdentityEndpointsExtensions.cs \"/cuenta/cerrar-sesion\"",
        "IdentityEndpointsExtensions.cs \"/cuenta/cerrar-sesion-en-todos-los-dispositivos\"",
        "IdentityEndpointsExtensions.cs \"/cuenta/iniciar-sesion-microsoft\"",
        "IdentityEndpointsExtensions.cs \"/cuenta/microsoft-callback\"",
        "IdentityEndpointsExtensions.cs CaducidadSesion.RutaSenalInteraccion",
        "IdiomaEndpoints.cs Ruta",
        "AsignacionesEndpoints.cs \"/asignaciones/exportar.xlsx\"",
        "ReportesEndpoints.cs \"/asignaciones.pdf\"",
        "ReportesEndpoints.cs \"/asignaciones.xlsx\"",
        "GestionesEndpoints.cs \"/gestiones/exportar.xlsx\"",
        "IncidenciasEndpoints.cs \"/incidencias/exportar.xlsx\"",
        "CuadroDireccionEndpoints.cs RutaExtranjerosDelMes",
        "FacturacionEndpoints.cs RutaCuotaDelOperador",
        "FacturacionEndpoints.cs RutaLiquidacionDelOperador",
        // Archivos que no son un Documento: justificantes, plantillas vacías, firmas, sellos, logos y adjuntos recibidos.
        "Blindaje42Endpoints.cs \"/blindaje42/certificaciones/{id:guid}/justificante\"",
        "RequisitosDocumentalesEndpoints.cs \"/requisitos-documentales/{id:guid}/archivo\"",
        "ClientesEndpoints.cs \"/clientes/plantilla-combinada.xlsx\"",
        "ClientesEndpoints.cs \"/clientes/plantilla.xlsx\"",
        "DocumentosEndpoints.cs \"/documentos/plantilla.xlsx\"",
        "ImportacionEndpoints.cs RutaPlantillaMaestra",
        "ComunicacionesEndpoints.cs \"/comunicaciones/adjuntos/{id:guid}/archivo\"",
        "FirmasGuardadasEndpoints.cs \"/empresas/{id:guid}/sello/archivo\"",
        "FirmasGuardadasEndpoints.cs \"/mi-firma/archivo\"",
        "SubcontratasEndpoints.cs \"/subcontratas/verificaciones/{id:guid}/evidencia\"",
        "LogoTenantEndpoints.cs \"/tenants/{id:guid}/logo\"",
        "InformacionCentroTecEndpoints.cs Plantilla",
        // Vista previa temporal del archivo de quien lo subió, antes del alta como Documento.
        "VistaPreviaSubidaMasivaEndpoints.cs Ruta",
        // Inbound: ingresos y contratos de acceso.
        "BitacoraIngresosEndpoints.cs RutaCsv",
        "BitacoraIngresosEndpoints.cs RutaExcel",
        "BitacoraIngresosEndpoints.cs RutaResumenPdf",
        "ContratosAccesoEndpoints.cs RutaExcel",
        "ImportacionEmpresasContratistasEndpoints.cs Ruta",
        // Sesión, conexiones y contacto.
        "SolicitudDemoEndpoints.cs string.Empty",
        "ExtensionTokenEndpoints.cs \"/cuenta/extension/token\"",
        "TenantsBeneficiariosExtensionEndpoints.cs \"/extension/tenants-beneficiarios\"",
        "ConectarMicrosoft365Endpoints.cs \"/integraciones/conectar-microsoft365\"",
        "ConectarMicrosoft365Endpoints.cs \"/integraciones/microsoft365-callback\"",
        "SesionSoporteEndpoints.cs \"/cuenta/soporte/abrir\"",
        "SesionSoporteEndpoints.cs \"/cuenta/soporte/cerrar\"",
        "SesionSoporteEndpoints.cs \"/cuenta/soporte/salir\"",
        "ClienteActivoEndpoints.cs \"/cuenta/cliente-activo\"",
        "VistaDemoEndpoints.cs \"/cuenta/vista-demo\"",
        "VistaVocabularioPreviewEndpoints.cs \"/cuenta/vista-vocabulario\"",
    ];

    [Fact]
    public void Toda_ruta_HTTP_dice_si_lleva_documentos_y_de_cuales()
    {
        string[] clasificadas = [.. RutasSoloGenerales, .. RutasTambienEspecificos, .. RutasSinDocumentos];
        clasificadas.Should().OnlyHaveUniqueItems("cada ruta tiene una sola clasificación");

        var raiz = RaizDelRepositorio();
        // El texto entero, y no línea a línea: una ruta puede ir en la línea siguiente a `MapGet(`.
        var medidas = ContarPorFichero(new Regex(@"\.Map(?:Get|Post|Put|Patch|Delete|Methods)\s*\(")).Keys
            .SelectMany(fichero => PatronRuta.Matches(SinComentarios(File.ReadAllText(Path.Combine(raiz, fichero))))
                .Select(m => $"{Path.GetFileName(fichero)} {m.Groups["ruta"].Value.Trim()}"))
            .Distinct().ToList();

        medidas.Should().BeEquivalentTo(clasificadas,
            "una ruta nueva se clasifica: si lleva Documentos o cifras de ellos hacia un tercero, solo generales; si es del Tenant " +
            "propietario, dice por qué incluye los específicos; si no los lleva, se anota");
    }

    // ---------- 3. Quién abre un archivo guardado ----------

    /// <summary>Los nombres con los que <c>src</c> llama a su almacén: por ellos se reconoce quién abre. Otro nombre es rojo.</summary>
    private const string NombresDelAlmacen = @"_?(?:[Aa]lmacen\w*|archivos|fileStorage)";

    private static readonly Regex PatronAbreArchivoGuardado = new(
        @"\b" + NombresDelAlmacen + @"\s*\.\s*Abrir\w*Async\s*\(|\bLecturaAlmacenadaParaAnalisis\s*\.\s*Leer\w*Async\s*\(", RegexOptions.Compiled);

    private static readonly Regex PatronDeclaraAlmacen = new(@"\bIFileStorageService\??\s+(?<nombre>\w+)\s*[,;)={\r\n]", RegexOptions.Compiled);

    private static readonly Dictionary<string, int> QuienAbreArchivos = new()
    {
        // --- Sale hacia un tercero: solo generales. ---
        ["src/CaeManager.Application/Documentos/PaqueteDocumental/ArmadoPaqueteDocumental.cs"] = 1,
        // Conector de plataforma CAE: parte de una acreditación.
        ["src/CaeManager.Application/Integraciones/ConectoresPlataformaCae/OperacionesConectorPlataformaCae.cs"] = 1,

        // --- También los específicos: el Tenant propietario, o un proceso suyo sobre un Documento concreto. ---
        ["src/CaeManager.Web/Features/Documentos/DocumentosEndpoints.cs"] = 1,
        ["src/CaeManager.Web/Features/Documentos/Components/DrawerGestionDocumento.razor.cs"] = 1,
        ["src/CaeManager.Web/Features/Auditoria/AuditoriaEndpoints.cs"] = 1,
        ["src/CaeManager.Application/HerramientasPdf/UnirPdfQuery.cs"] = 1,
        ["src/CaeManager.Application/Documentos/Commands/FirmarDocumentoEnCampo/FirmarDocumentoEnCampoCommand.cs"] = 3,
        ["src/CaeManager.Application/Documentos/Verificacion/VerificacionIaDocumentoService.cs"] = 1,
        ["src/CaeManager.Application/Documentos/ValidacionOficial/ValidacionDocumentoOficialService.cs"] = 1,
        ["src/CaeManager.Application/Trabajadores/Deteccion/DeteccionTrabajadoresService.cs"] = 1,
        // Exportación completa: todo lo del Tenant propietario, con el destinatario de cada Documento en su fila.
        ["src/CaeManager.Infrastructure/Exportacion/ExportacionCompletaTenant.cs"] = 1,
        ["src/CaeManager.Application/Exportacion/DescargarExportacionCompletaCommand.cs"] = 1,

        // --- El Tenant TCE abre lo que le entregaron: los generales y los suyos los separa la función de lectura de PostgreSQL. ---
        ["src/CaeManager.Application/Inbound/ContratosAcceso/EvidenciasInbound/EvidenciasInboundPuertos.cs"] = 1,
        ["src/CaeManager.Application/Inbound/ContratosAcceso/EvidenciasInbound/ObtenerCopiaCertificadoAptitudQuery.cs"] = 1,
        ["src/CaeManager.Infrastructure/Inbound/FileStorage/AdaptadorAlmacenOriginalesInbound.cs"] = 1,

        // --- No es un Documento: adjuntos recibidos, plantillas, formularios del Centro, firmas, sellos, logos y justificantes. ---
        ["src/CaeManager.Application/Comunicaciones/Commands/ActualizarDocumentoDesdeAdjunto/ActualizarDocumentoDesdeAdjuntoCommand.cs"] = 1,
        ["src/CaeManager.Application/Comunicaciones/LecturaVega/LectorVegaAdjunto.cs"] = 1,
        ["src/CaeManager.Application/Comunicaciones/RepartoAdjuntos.cs"] = 1,
        ["src/CaeManager.Web/Features/Comunicaciones/ComunicacionesEndpoints.cs"] = 1,
        ["src/CaeManager.Application/Inbound/FormulariosCentro/CopiasFormularioCentroTecQueries.cs"] = 1,
        ["src/CaeManager.Application/Inbound/InformacionCentro/InformacionCentroTec.cs"] = 1,
        ["src/CaeManager.Infrastructure/Inbound/Autorizacion/LectorArchivoFormularioCentroTecEnBase.cs"] = 1,
        ["src/CaeManager.Application/Plantillas/Commands/ConfirmarPlantillaDocumentoVersion/ConfirmarPlantillaDocumentoVersionCommandHandler.cs"] = 1,
        ["src/CaeManager.Application/Plantillas/Commands/GenerarDocumentoIndividual/GenerarDocumentoIndividualCommandHandler.cs"] = 1,
        ["src/CaeManager.Web/Features/Plantillas/Pages/ConfigurarPlantilla.razor.cs"] = 1,
        ["src/CaeManager.Web/Features/Centros/RequisitosDocumentalesEndpoints.cs"] = 1,
        ["src/CaeManager.Web/Features/Blindaje42/Blindaje42Endpoints.cs"] = 1,
        ["src/CaeManager.Web/Features/Documentos/FirmasGuardadasEndpoints.cs"] = 2,
        ["src/CaeManager.Web/Features/Subcontratas/SubcontratasEndpoints.cs"] = 1,
        ["src/CaeManager.Web/Features/Tenants/LogoTenantEndpoints.cs"] = 1,

        // --- El propio almacén: abre lo que otro eligió. ---
        ["src/CaeManager.Application/Common/Archivos/LecturaAlmacenadaParaAnalisis.cs"] = 2,
        ["src/CaeManager.Application/Common/Archivos/VerificadorArchivoAlmacenado.cs"] = 1,
    };

    [Fact]
    public void Quien_abre_un_archivo_guardado_esta_clasificado()
    {
        Divergencias(QuienAbreArchivos, ContarPorFichero(PatronAbreArchivoGuardado)
                .Where(x => !x.Key.StartsWith("src/CaeManager.Infrastructure/Persistence/Seed/", StringComparison.Ordinal))
                .ToDictionary(x => x.Key, x => x.Value))
            .Should().BeEmpty("quien abre un archivo puede sacarlo: di si es de un Documento y, si llega a un tercero, que sea de un general");
    }

    [Fact]
    public void Todo_almacen_se_llama_como_lo_busca_la_prueba_de_quien_abre()
    {
        var raiz = RaizDelRepositorio();
        var nombres = ContarPorFichero(PatronDeclaraAlmacen).Keys
            .SelectMany(fichero => PatronDeclaraAlmacen.Matches(SinComentarios(File.ReadAllText(Path.Combine(raiz, fichero))))
                .Select(m => m.Groups["nombre"].Value))
            .Distinct().ToList();

        nombres.Should().NotBeEmpty();
        nombres.Should().OnlyContain(n => Regex.IsMatch(n, "^" + NombresDelAlmacen + "$"),
            "con otro nombre, quien abra un archivo no saldría en la lista de arriba: usa uno de los que hay o añádelo a NombresDelAlmacen");
    }

    // ---------- 4. Quién adjunta a un correo ----------

    /// <summary>El correo de avisos (<c>IEmailService</c>) y WhatsApp no admiten adjuntos: solo el de una conversación.</summary>
    private static readonly Regex PatronAdjuntaAUnCorreo = new(@"\bnew\s+AdjuntoParaEnviarDto\s*\(", RegexOptions.Compiled);

    private static readonly Dictionary<string, int> QuienAdjunta = new()
    {
        // Lo que la persona elige de su equipo.
        ["src/CaeManager.Web/Features/Comunicaciones/AdjuntosCorreo.cs"] = 1,
        // El informe de vigencia y el paquete documental de la Visita: solo generales.
        ["src/CaeManager.Web/Features/Reportes/Pages/Reportes.razor.cs"] = 1,
        ["src/CaeManager.Web/Features/Visitas/Pages/VisitaDetalle.razor.cs"] = 1,
        ["src/CaeManager.Web/Features/Visitas/Pages/Visitas.razor.cs"] = 1,
    };

    [Fact]
    public void Quien_adjunta_un_archivo_a_un_correo_esta_clasificado()
    {
        Divergencias(QuienAdjunta, ContarPorFichero(PatronAdjuntaAUnCorreo)).Should().BeEmpty(
            "un correo llega a un tercero: lo que se adjunta desde la aplicación lleva solo Documentos generales");
    }

    private static string SinComentarios(string codigo) => Regex.Replace(codigo, @"^\s*(?://|\*|/\*).*$", string.Empty, RegexOptions.Multiline);
}
