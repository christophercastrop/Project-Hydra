using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Todo endpoint que sirve un binario está catalogado, y el que lo sirve a partir de un Id de la ruta
/// tiene su prueba de aislamiento entre Tenants bajo <c>cae_app_runtime</c>
/// (<c>DescargasConIdDeOtroTenantBajoRuntimeTests</c>, o la del logo para <c>/tenants/{id}/logo</c>):
/// pedir el Id de un recurso de otro Tenant da 404 o 403, sin bytes y sin <c>Content-Disposition</c>.
///
/// <para>
/// Es un trinquete por fichero: cuenta las llamadas que entregan un binario (<c>Results.File</c>,
/// <c>Results.Stream</c>, <c>Results.Bytes</c>, <c>PhysicalFile</c>, <c>LocalFile</c> y
/// <c>SendFileAsync</c>) en todo <c>src</c>. Un fichero nuevo que sirva binarios, o una llamada más en uno
/// conocido, hace fallar el test hasta que alguien lo clasifique aquí: «por Id», con su ruta en la prueba
/// de integración, o «sin Id», con el motivo. Un recuento que baja también falla, para que el catálogo no
/// se quede con entradas que ya no existen.
/// </para>
///
/// <para>
/// Alcance: el Id de la ruta (un literal con <c>{</c>). Un Id que llega por query string (<c>?clienteId=</c>) no
/// lo detecta: los informes y exportaciones que lo reciben están marcados «sin Id de ruta» y no tienen todavía
/// prueba con el Id de otro Tenant.
/// </para>
/// </summary>
public class EndpointsQueSirvenBinariosEstanCatalogadosTests
{
    private static readonly Regex LlamadaBinaria = new(
        @"\b(?:Typed)?Results\.(?:File|Stream|Bytes|PhysicalFile|LocalFile)\s*\(|\bSendFileAsync\s*\(",
        RegexOptions.Compiled);

    /// <summary>Literal de ruta con un parámetro: <c>"/algo/{id:guid}/archivo"</c>.</summary>
    private static readonly Regex RutaConParametro = new(@"""(?<ruta>/[^""\s]*\{[^""\s]*)""", RegexOptions.Compiled);

    private const string PruebaDeDescargas = "tests/CaeManager.IntegrationTests/Tenants/DescargasConIdDeOtroTenantBajoRuntimeTests.cs";
    private const string PruebaDelLogo = "tests/CaeManager.IntegrationTests/Tenants/LogoTenantEndpointBajoRlsTests.cs";

    /// <summary>
    /// El original del Tenant TEC pedido desde la validación Inbound lleva dos Ids (contrato y Documento) y una lectura entre
    /// Tenants autorizada: lo recorre su prueba bajo <c>cae_app_runtime</c>, desde otro Tenant TCE y con un contrato que no
    /// existe, en vez de la del Administrador de su propio Tenant.
    /// </summary>
    private const string PruebaDeLaValidacionInbound = "tests/CaeManager.IntegrationTests/Inbound/AutorizacionesLectura/EvidenciasInboundBajoRuntimeTests.cs";

    /// <summary>
    /// El PDF de la Información del Centro para el visor del Tenant TEC (B-29 PR 4): una versión por Id de ruta, con lectura entre
    /// Tenants autorizada. Lo recorre su prueba bajo <c>cae_app_runtime</c>, desde otro Tenant TEC y con una versión que no existe.
    /// </summary>
    private const string PruebaDeLaInformacionDelCentro = "tests/CaeManager.IntegrationTests/Inbound/InformacionCentro/InformacionCentroBajoRuntimeTests.cs";

    /// <summary>
    /// La vista previa de la Subida múltiple no lee la base: el vale al azar de la ruta sirve solo a la persona que subió el
    /// archivo. Su prueba lo pide con otra persona, con un vale retirado y con uno que no existe.
    /// </summary>
    private const string PruebaDeLaVistaPrevia = "tests/CaeManager.Web.Tests/VistaPreviaSubidaMasivaEndpointsTests.cs";

    /// <summary>Ruta → prueba de integración que la recorre con el Id de otro Tenant.</summary>
    private static readonly Dictionary<string, string> RutasPorId = new()
    {
        ["/documentos/{id:guid}/archivo"] = PruebaDeDescargas,
        ["/documentos/revision-ia/{revisionId:guid}/archivo"] = PruebaDeDescargas,
        ["/subcontratas/verificaciones/{id:guid}/evidencia"] = PruebaDeDescargas,
        ["/blindaje42/certificaciones/{id:guid}/justificante"] = PruebaDeDescargas,
        ["/auditoria/{id:guid}/archivo-anterior"] = PruebaDeDescargas,
        ["/visitas/{id:guid}/paquete-documental.zip"] = PruebaDeDescargas,
        ["/empresas/{id:guid}/paquete-documental.zip"] = PruebaDeDescargas,
        ["/comunicaciones/adjuntos/{id:guid}/archivo"] = PruebaDeDescargas,
        ["/requisitos-documentales/{id:guid}/archivo"] = PruebaDeDescargas,
        ["/empresas/{id:guid}/sello/archivo"] = PruebaDeDescargas,
        ["/extension/acreditaciones/{id:guid}/archivo"] = PruebaDeDescargas,
        ["/tenants/{id:guid}/logo"] = PruebaDelLogo,
        ["/documentos/subida-masiva/vista-previa/{vale}"] = PruebaDeLaVistaPrevia,
        ["/inbound/validacion/contratos/{contratoAccesoId:guid}/documentos/{documentoId:guid}/archivo"] = PruebaDeLaValidacionInbound,
        ["/inbound/evidencias/{evidenciaId:guid}/certificado"] = PruebaDeLaValidacionInbound,
        ["/inbound/informacion-centro-tec/versiones/{versionId:guid}/archivo"] = PruebaDeLaInformacionDelCentro,
    };

    /// <summary>Ruta con Id en un fichero que sirve binarios, pero que no sirve ninguno → dónde se prueba entre Tenants.</summary>
    private static readonly Dictionary<string, string> RutasPorIdSinBinario = new()
    {
        ["/extension/acreditaciones/{id:guid}/entrega"] = "emite el ticket: DescargasConIdDeOtroTenantBajoRuntimeTests.Preparar_la_entrega_*",
    };

    /// <summary>
    /// Fichero → llamadas binarias y por qué. «Por Id» quiere decir que alguna de sus rutas recibe el Id
    /// de un recurso; el resto de sus llamadas son exportaciones o plantillas generadas en memoria, que
    /// leen bajo el Tenant de la petición y no reciben el Id de ningún recurso.
    /// </summary>
    private static readonly Dictionary<string, (int Llamadas, string Motivo)> Catalogo = new()
    {
        ["src/CaeManager.Web/Features/Documentos/DocumentosEndpoints.cs"] = (3, "por Id: /documentos/{id}/archivo y /documentos/revision-ia/{revisionId}/archivo, que comparten el único Results.File de ServirEnLinea; además plantilla.xlsx y exportar.xlsx, generadas"),
        ["src/CaeManager.Web/Features/Documentos/VistaPreviaSubidaMasivaEndpoints.cs"] = (1, "por vale: PDF temporal de la fila abierta en la Subida múltiple, solo para quien lo subió"),
        ["src/CaeManager.Web/Features/Subcontratas/SubcontratasEndpoints.cs"] = (2, "por Id: evidencia de la verificación; además exportar.xlsx"),
        ["src/CaeManager.Web/Features/Blindaje42/Blindaje42Endpoints.cs"] = (1, "por Id: justificante de una solicitud de certificación de la TGSS"),
        ["src/CaeManager.Web/Features/Auditoria/AuditoriaEndpoints.cs"] = (2, "por Id: archivo-anterior; además exportar.xlsx"),
        ["src/CaeManager.Web/Features/Visitas/VisitasEndpoints.cs"] = (2, "por Id: paquete-documental.zip; además exportar.xlsx"),
        ["src/CaeManager.Web/Features/Comunicaciones/ComunicacionesEndpoints.cs"] = (1, "por Id: adjunto de correo"),
        ["src/CaeManager.Web/Features/Centros/RequisitosDocumentalesEndpoints.cs"] = (1, "por Id: plantilla del requisito del Centro"),
        ["src/CaeManager.Web/Features/Documentos/FirmasGuardadasEndpoints.cs"] = (2, "por Id: sello de la Empresa; /mi-firma/archivo es la del usuario actual, sin Id"),
        ["src/CaeManager.Web/Features/Tenants/LogoTenantEndpoints.cs"] = (1, "por Id: logo del Tenant"),
        ["src/CaeManager.Web/Features/Extension/EntregaArchivoExtensionEndpoints.cs"] = (1, "por Id: archivo de una Acreditación pendiente, con ticket"),
        ["src/CaeManager.Web/Features/Inbound/Validacion/ArchivoValidacionInboundEndpoints.cs"] = (1, "por Id: original del Tenant TEC desde la validación Inbound (contrato y Documento en la ruta)"),
        ["src/CaeManager.Web/Features/Inbound/ContratosAcceso/CopiaCertificadoAptitudEndpoints.cs"] = (1, "por Id: copia del certificado de aptitud guardada en el Tenant TCE (la evidencia en la ruta)"),
        ["src/CaeManager.Web/Features/Inbound/TenantTec/InformacionCentroTecEndpoints.cs"] = (1, "por Id: PDF de una versión de la Información del Centro para el visor del Tenant TEC (la versión en la ruta)"),
        ["src/CaeManager.Web/Features/Inbound/ContratosAcceso/ContratosAccesoEndpoints.cs"] = (1, "sin Id de ruta: exportación Excel del listado de contratos de acceso; recibe empresa, centro, tipo y estado por query como filtros sobre lo que devuelve ObtenerContratosAccesoQuery, acotada por el Tenant, LeerInbound y la Asignación de Cartera (ContratosAccesoEndpointsTests)"),
        ["src/CaeManager.Web/Features/Inbound/AccesoFisico/BitacoraIngresosEndpoints.cs"] = (3, "sin Id de ruta: exportación CSV y Excel de la bitácora de ingresos y PDF del resumen de permanencia; reciben centro y empresa por query como filtros de ObtenerBitacoraIngresosQuery y ObtenerInformePermanenciaQuery, acotadas por el Tenant, LeerInbound y la Asignación de Cartera (BitacoraIngresosBajoRuntimeTests; el PDF, en el unit BitacoraIngresosEndpointsTests)"),
        ["src/CaeManager.Web/Features/Asignaciones/AsignacionesEndpoints.cs"] = (1, "sin Id: exportación"),
        ["src/CaeManager.Web/Features/Centros/CentrosEndpoints.cs"] = (1, "sin Id: exportación"),
        ["src/CaeManager.Web/Features/Clientes/ClientesEndpoints.cs"] = (3, "sin Id: exportación y dos plantillas"),
        ["src/CaeManager.Web/Features/CuadroDireccion/CuadroDireccionEndpoints.cs"] = (1, "sin Id de ruta: exportación; recibe tenantId por query, sin prueba entre Tenants aquí"),
        ["src/CaeManager.Web/Features/Empresas/EmpresasEndpoints.cs"] = (2, "sin Id: exportación; con Id: paquete documental"),
        ["src/CaeManager.Web/Features/Facturacion/FacturacionEndpoints.cs"] = (3, "sin Id de ruta: exportaciones; una recibe clienteId por query, sin prueba entre Tenants aquí; la liquidación del Operador CAE la acota su consulta al Tenant de origen (CobrosLiquidacionOperadorCaeRlsTests)"),
        ["src/CaeManager.Web/Features/Gestiones/GestionesEndpoints.cs"] = (1, "sin Id: exportación"),
        ["src/CaeManager.Web/Features/Importacion/ImportacionEndpoints.cs"] = (1, "sin Id: plantilla maestra en blanco, generada en memoria"),
        ["src/CaeManager.Web/Features/Incidencias/IncidenciasEndpoints.cs"] = (1, "sin Id: exportación"),
        ["src/CaeManager.Web/Features/Proyectos/ProyectosEndpoints.cs"] = (1, "sin Id: exportación"),
        ["src/CaeManager.Web/Features/Trabajadores/TrabajadoresEndpoints.cs"] = (1, "sin Id: exportación"),
        ["src/CaeManager.Web/Features/Vehiculos/VehiculosEndpoints.cs"] = (1, "sin Id: exportación"),
        ["src/CaeManager.Web/Reportes/ReportesEndpoints.cs"] = (4, "sin Id de ruta: informes generados; reciben clienteId/centroId por query, sin prueba entre Tenants aquí"),
    };

    [Fact]
    public void Cada_fichero_que_sirve_binarios_esta_en_el_catalogo_con_su_recuento()
    {
        var medido = FicherosQueSirvenBinarios();

        medido.Should().NotBeEmpty("control positivo: el patrón encuentra las descargas que ya existen");
        medido.Should().ContainKey("src/CaeManager.Web/Features/Documentos/DocumentosEndpoints.cs", "control positivo");

        var esperado = Catalogo.ToDictionary(p => p.Key, p => p.Value.Llamadas);
        medido.Should().Equal(esperado,
            "un endpoint nuevo que sirva un binario se clasifica aquí; si recibe el Id de un recurso, su ruta va "
            + "en RutasPorId y se recorre en DescargasConIdDeOtroTenantBajoRuntimeTests con el Id de otro Tenant");
    }

    [Fact]
    public void Toda_ruta_con_parametro_de_un_fichero_que_sirve_binarios_tiene_prueba_entre_Tenants()
    {
        var raiz = RaizDelRepositorio();
        var rutas = FicherosQueSirvenBinarios().Keys
            .SelectMany(fichero => RutaConParametro.Matches(File.ReadAllText(Path.Combine(raiz, fichero)))
                .Select(m => m.Groups["ruta"].Value))
            .ToHashSet();

        rutas.Should().Contain("/documentos/{id:guid}/archivo", "control positivo: el patrón de ruta lee los literales");
        rutas.ExceptWith(RutasPorIdSinBinario.Keys);
        rutas.Should().BeSubsetOf(RutasPorId.Keys,
            "una ruta con parámetro en un fichero que sirve binarios recibe el Id de un recurso: necesita su "
            + "prueba con el Id de otro Tenant");
        RutasPorId.Keys.Should().BeSubsetOf(rutas,
            "cada ruta catalogada existe en el código, en un fichero que sirve binarios: una ruta renombrada o "
            + "retirada se corrige aquí y en su prueba, para que el catálogo no recorra rutas que ya no existen");
    }

    /// <summary>Las pruebas llaman a los manejadores: sin esto, una ruta que Program.cs no registra daría 404 con todo en verde.</summary>
    [Fact]
    public void Cada_fichero_que_sirve_binarios_registra_sus_rutas_en_Program()
    {
        var raiz = RaizDelRepositorio();
        var programa = File.ReadAllText(Path.Combine(raiz, "src/CaeManager.Web/Program.cs"));

        foreach (var fichero in Catalogo.Keys)
        {
            var mapeo = Regex.Match(File.ReadAllText(Path.Combine(raiz, fichero)), @"\bstatic\s+IEndpointRouteBuilder\s+(?<nombre>Map\w+)\(");
            mapeo.Success.Should().BeTrue($"{fichero} declara su método Map*");
            Regex.IsMatch(programa, $@"(?m)^\s*\w+\.{mapeo.Groups["nombre"].Value}\(\);")
                .Should().BeTrue($"Program.cs llama a {mapeo.Groups["nombre"].Value}, de {fichero}");
        }
    }

    /// <summary>
    /// El token de extensión vale ocho horas: si entrase aquí, sacaría cualquier Documento visible sin ticket, sin cupo
    /// y sin Acreditación pendiente. Su única vía es <c>/extension/acreditaciones/{id}/archivo</c>.
    /// </summary>
    [Fact]
    public void El_archivo_de_un_Documento_solo_admite_la_cookie_de_sesion()
    {
        var fuente = File.ReadAllText(Path.Combine(RaizDelRepositorio(), "src/CaeManager.Web/Features/Documentos/DocumentosEndpoints.cs"));

        var mapeo = Regex.Match(fuente, @"""/documentos/\{id:guid\}/archivo""[^;]*;");

        mapeo.Success.Should().BeTrue("control positivo: el mapeo de la ruta se encuentra");
        mapeo.Value.Should().Contain("AuthenticationSchemes = IdentityConstants.ApplicationScheme");
        mapeo.Value.Should().NotContain("Policies.");
    }

    /// <summary>
    /// El visor de Revisión IA (D-49, opción C): solo la cookie de sesión, como el archivo por Id, y solo los roles que ven
    /// la pestaña. El manejador vuelve a comprobar el rol efectivo, que bajo una Sesión Privilegiada no existe.
    /// </summary>
    [Fact]
    public void El_archivo_del_visor_de_Revision_IA_solo_admite_la_cookie_de_sesion_y_los_roles_de_la_pestana()
    {
        var fuente = File.ReadAllText(Path.Combine(RaizDelRepositorio(), "src/CaeManager.Web/Features/Documentos/DocumentosEndpoints.cs"));

        var mapeo = Regex.Match(fuente, @"""/documentos/revision-ia/\{revisionId:guid\}/archivo""[^;]*;");

        mapeo.Success.Should().BeTrue("control positivo: el mapeo de la ruta se encuentra");
        mapeo.Value.Should().Contain("ServirArchivoDeRevisionIaAsync");
        mapeo.Value.Should().Contain("AuthenticationSchemes = IdentityConstants.ApplicationScheme");
        mapeo.Value.Should().Contain("Roles = string.Join(',', ColaRevisionIa.RolesQueAccedenALaPestana)");
        mapeo.Value.Should().NotContain("Policies.");
    }

    [Fact]
    public void Cada_ruta_por_Id_aparece_en_su_prueba_de_integracion()
    {
        var raiz = RaizDelRepositorio();
        foreach (var (ruta, prueba) in RutasPorId)
        {
            var fuente = File.ReadAllText(Path.Combine(raiz, prueba));
            // En la prueba de descargas, la ruta tiene que estar en Rutas(), la lista que alimenta las teorías:
            // que aparezca en otra parte del fichero (el switch, la siembra) no la recorre.
            if (prueba == PruebaDeDescargas)
                fuente = BloqueDeRutas.Match(fuente) is { Success: true } bloque
                    ? bloque.Value
                    : throw new InvalidOperationException($"No se encontró Rutas() en {prueba}.");
            fuente.Should().Contain($"\"{ruta}\"", $"{prueba} recorre {ruta} con el Id de un recurso de otro Tenant");
        }
    }

    /// <summary>El cuerpo de <c>TheoryData&lt;string&gt; Rutas() =&gt; [ … ];</c> de la prueba de descargas.</summary>
    private static readonly Regex BloqueDeRutas = new(@"TheoryData<string>\s+Rutas\(\)\s*=>\s*\[(?<lista>[^\]]*)\];", RegexOptions.Compiled);

    private static Dictionary<string, int> FicherosQueSirvenBinarios()
    {
        var raiz = RaizDelRepositorio();
        var src = Path.Combine(raiz, "src");
        return Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(f => !EnCarpetaGenerada(f))
            .Select(f => (Fichero: Path.GetRelativePath(raiz, f).Replace('\\', '/'), Llamadas: LlamadaBinaria.Matches(File.ReadAllText(f)).Count))
            .Where(x => x.Llamadas > 0)
            .ToDictionary(x => x.Fichero, x => x.Llamadas);
    }

    private static bool EnCarpetaGenerada(string fichero)
    {
        var partes = fichero.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return partes.Contains("bin") || partes.Contains("obj");
    }

    private static string RaizDelRepositorio()
    {
        var directorio = new DirectoryInfo(AppContext.BaseDirectory);
        while (directorio is not null && !File.Exists(Path.Combine(directorio.FullName, "CaeManager.slnx")))
            directorio = directorio.Parent;
        return directorio?.FullName ?? throw new InvalidOperationException("No se encontró CaeManager.slnx.");
    }
}
