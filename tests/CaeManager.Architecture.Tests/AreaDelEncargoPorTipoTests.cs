using System.Reflection;
using System.Runtime.CompilerServices;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Architecture.Tests.Soporte;
using FluentAssertions;
using MediatR;
using Xunit;

namespace CaeManager.Architecture.Tests
{
    /// <summary>
    /// <b>El área de <see cref="ActosExcluidosDelEncargo"/> se resuelve por tipo, no por la carpeta</b> (ADR-013, paso
    /// M0c). Antes, el área era el primer segmento del espacio de nombres tras <c>CaeManager.Application.</c>: mover
    /// <c>AutorizacionesLectura</c> a <c>CaeManager.Application.Inbound.*</c> (paso M1) le habría dado el área
    /// «Inbound», que no está excluida, y la habría abierto a quien administra por Encargo de administración no pleno.
    ///
    /// <para>
    /// <b>Lo que observa</b>: por reflexión, toda petición concreta de los ensamblados de <c>src</c>, su
    /// <see cref="AreaDelEncargoAttribute"/>, el módulo que le da el registro de M0a (<see cref="RegistroDeModulos"/>,
    /// solo desde tests) y el resultado de <see cref="ActosExcluidosDelEncargo.Excluye"/> sobre una instancia sin
    /// inicializar. <b>Lo que NO observa</b>: si la clasificación de un área es acertada —eso es una decisión (D-8)—,
    /// ni el comportamiento del behavior en ejecución, que fijan los tests de Application.
    /// </para>
    /// </summary>
    public class AreaDelEncargoPorTipoTests
    {
        /// <summary>
        /// Los ensamblados de <c>src</c>: cualquiera puede declarar una petición que pase por el pipeline. Que la lista
        /// coincida con los proyectos de <c>src</c> en disco lo comprueba
        /// <see cref="El_inventario_recorre_todos_los_ensamblados_de_src"/>.
        /// </summary>
        private static readonly string[] EnsambladosDeSrc =
        [
            "CaeManager.Application", "CaeManager.Domain", "CaeManager.Infrastructure", "CaeManager.Migrations.PostgreSQL",
            "CaeManager.Web",
        ];

        private static readonly Type[] TiposDeSrc = EnsambladosDeSrc.SelectMany(n => Assembly.Load(n).GetTypes()).ToArray();

        /// <summary>
        /// Las peticiones concretas e instanciables de <c>src</c>, de respuesta y de flujo. Una definición genérica abierta no
        /// se puede instanciar sin inicializar (no es un tipo cerrado); la vigila aparte
        /// <see cref="Ninguna_peticion_generica_abierta_queda_sin_marca"/>.
        /// </summary>
        private static readonly List<Type> Peticiones = TiposDeSrc
            .Where(t => t is { IsAbstract: false, IsInterface: false, IsGenericTypeDefinition: false } && EsPeticion(t))
            .ToList();

        /// <summary>
        /// Una petición de MediatR: de respuesta (<see cref="IBaseRequest"/>) o de flujo (<see cref="IStreamRequest{TResponse}"/>,
        /// que no deriva de <see cref="IBaseRequest"/>; Codex r2, #2241). Definida aquí y no tomada de Application para que
        /// el instrumento no dependa del código que vigila.
        /// </summary>
        private static bool EsPeticion(Type t) =>
            typeof(IBaseRequest).IsAssignableFrom(t)
            || t.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IStreamRequest<>));

        /// <summary>
        /// El segmento del espacio de nombres tras <c>CaeManager.Application.</c>: la regla anterior a M0c. Ya no la usa
        /// Application; aquí sirve de control de sensibilidad (lo que la carpeta habría dado) y para exigir que la marca
        /// coincida con la carpeta mientras la petición no se haya movido.
        /// </summary>
        private static string? Carpeta(Type t)
        {
            const string raiz = "CaeManager.Application.";
            if (t.Namespace is not { } espacio || !espacio.StartsWith(raiz, StringComparison.Ordinal))
                return null;

            var resto = espacio[raiz.Length..];
            var fin = resto.IndexOf('.', StringComparison.Ordinal);
            return fin < 0 ? resto : resto[..fin];
        }

        /// <summary>
        /// La carpeta de área de una petición: como <see cref="Carpeta"/>, pero saltando el segmento de módulo (Inbound,
        /// Outbound, Nucleo; ADR-013 § 4.7). Tras M1, <c>CaeManager.Application.Inbound.ContratosAcceso.X</c> está en la
        /// carpeta de área <c>ContratosAcceso</c>; sirve para seguir exigiendo que la marca coincida con su carpeta en las
        /// peticiones movidas. <see cref="Carpeta"/> se queda como la regla anterior, para los controles de sensibilidad.
        /// </summary>
        private static string? CarpetaDeArea(Type t)
        {
            const string raiz = "CaeManager.Application.";
            if (t.Namespace is not { } espacio || !espacio.StartsWith(raiz, StringComparison.Ordinal))
                return null;

            var segmentos = espacio[raiz.Length..].Split('.');
            return segmentos is ["Inbound" or "Outbound" or "Nucleo", var area, ..] ? area : segmentos[0];
        }

        /// <summary>
        /// El conjunto de peticiones que <see cref="ActosExcluidosDelEncargo.Excluye"/> deja fuera del encargo no pleno,
        /// congelado del resultado de <c>main</c> en 05e5e1a0d (antes de M0c). Va por nombre sin espacio de nombres para
        /// que sobreviva a M1: mover una petición no debe tocar esta lista. <c>ObtenerAuditoriaQuery</c> entra
        /// porque sin inicializar lleva <c>EntidadId</c> nulo, su variante excluida.
        /// </summary>
        private static readonly string[] ExcluidasCongeladas =
        [
            "ActualizarDeteccionTrabajadoresGlobalCommand",
            "ActualizarLecturaIaGlobalCommand",
            "ActualizarLineaWhatsAppCommand",
            "ActualizarPerfilDocumentoOficialGlobalCommand",
            "ActualizarPresupuestoIaCommand",
            "ActualizarSeguridadAccesoCommand",
            "ActualizarTarifaClienteCommand",
            "ActualizarVerificacionIaGlobalCommand",
            "AnalizarImportacionExcelQuery",
            "AnalizarPlantillaClientesQuery",
            "AnalizarPlantillaCombinadaQuery",
            "AnalizarPlantillaDocumentosQuery",
            "AnalizarPlantillaMaestraQuery",
            // Propuestas propias del Tenant TEC, solo con cuenta de Administrador del Tenant propietario.
            "GestionarPropuestaSubcontratacionTecCommand",
            "ObtenerPropuestasSubcontratacionTecQuery",
            "AsignarTrabajadorContratoAccesoCommand",
            // Partida 1 de Inbound: la asignación en lote del drawer «Asignar Trabajadores», el área del singular.
            "AsignarTrabajadoresContratoAccesoCommand",
            // B-29: el acuse de la Información del Centro del Tenant TEC es AutorizacionesLectura, como su lista.
            "AcusarInformacionCentroCommand",
            "BuscarDatosPurgablesCommand",
            "CancelarPurgaCommand",
            "ComprobarAccesoBuzonQuery",
            "ConcederCapacidadTenantCommand",
            "ConectarBuzonMicrosoft365Command",
            "ConfirmarYEnviarPrimerAvisoCommand",
            "CrearLineaWhatsAppCommand",
            // B-29: la descarga del PDF de la Información del Centro del Tenant TEC, AutorizacionesLectura como su lista.
            "DescargarCopiaFormularioCentroTecQuery",
            "DescargarFormularioCentroTecQuery",
            "DescargarInformacionCentroTecQuery",
            "CrearTarifaClienteCommand",
            // B-09b: el consentimiento único del Tenant TEC y la revocación por Tenant TCE son AutorizacionesLectura, como
            // las autorizaciones M1 que sustituyen: fuera del encargo no pleno.
            "DarConsentimientoLecturaCommand",
            // Primer acceso: la respuesta de la propia Empresa contratista, nunca de quien la opera por encargo.
            "ContinuarSinAutorizarLecturaCommand",
            "ObtenerPrimerAccesoTecQuery",
            "DecidirContratoAccesoTecCommand",
            "DecidirIncidenteSeguridadCommand",
            "DecidirTenantTceCommand",
            "DenegarSolicitudDerechoCommand",
            "DescargarExportacionCompletaCommand",
            "DesconectarBuzonCommand",
            "DiagnosticarDatosPurgablesCommand",
            "EjecutarImportacionCombinadaCommand",
            "EjecutarImportacionCommand",
            "EjecutarImportacionMaestraCommand",
            "EjecutarPurgaCommand",
            "EliminarTarifaClienteCommand",
            "EnviarNotificacionCompletaCommand",
            "FijarAcuseAutomaticoBuzonCommand",
            // Plazo de conservación de los Documentos (decisión del 2026-11-18): solo el Administrador del Tenant propietario.
            "FijarPlazoRetencionDocumentosCommand",
            "FijarPlazoRetencionTipoDocumentoCommand",
            "FijarResponsableBuzonCommand",
            "GenerarClaveApiCommand",
            "GenerarFormularioCentroTecCommand",
            "GuardarConexionPlataformaCaeCommand",
            "IniciarTramitacionSolicitudDerechoCommand",
            "ListarSolicitudesDerechoInteresadoQuery",
            "MarcarCobroLiquidacionOperadorCaeCommand",
            "MarcarTenantAvisadoCommand",
            "ObtenerAccesosDocumentosSensiblesQuery",
            // Partida 1 de Inbound: el detalle del contrato del Tenant TEC con sus asignaciones, el área de su Command.
            "ObtenerAsignacionesContratoTecQuery",
            "ObtenerAsignacionesSinContratoVisibleTecQuery",
            "ObtenerAuditoriaIaQuery",
            "ObtenerAuditoriaQuery",
            "ObtenerAutorizacionesLecturaQuery",
            // B-09b: el aviso de contrato nuevo responde con DecidirTenantTceCommand y comparte su área.
            "ObtenerAvisosContratoNuevoQuery",
            // AF-04: el carné del Trabajador del Tenant TEC lee por la lectura entre Tenants de AutorizacionesLectura y queda
            // excluido del encargo no pleno como el resto del área.
            "ObtenerCarnesTecQuery",
            "ObtenerClavesApiDeMiOrganizacionQuery",
            "ObtenerClavesApiQuery",
            "ObtenerCobrosLiquidacionOperadorCaeQuery",
            "ObtenerContactoSeguridadDeMiOrganizacionQuery",
            "ObtenerContactoSeguridadVigenteQuery",
            "ObtenerContactosSeguridadPropuestosQuery",
            "ObtenerCopiasFormularioCentroTecQuery",
            "ObtenerHistorialImportacionesQuery",
            "ObtenerIncidenteSeguridadQuery",
            // B-29: la Información del Centro que lista el Tenant TEC es AutorizacionesLectura, como su carné.
            "ObtenerInformacionCentroTecQuery",
            // AF-15: los ingresos de los Trabajadores del Tenant TEC leen por una lectura entre Tenants del mismo tipo que el
            // carné y quedan excluidos del encargo no pleno como el resto del área AutorizacionesLectura.
            "ObtenerIngresosTecQuery",
            "ObtenerLineasWhatsAppQuery",
            "ObtenerPerfilTrabajadorQuery",
            "ObtenerQuienLeeQuery",
            "ObtenerRegistroAuditoriaPorIdQuery",
            // Demo Inbound P1: los Requerimientos del Tenant TEC son AutorizacionesLectura, como el resto de la carpeta.
            "ObtenerRequerimientosTecQuery",
            "ObtenerHistorialDocumentalTecQuery",
            // IN-12 combina las dos consultas excluidas del Tenant TEC y conserva la misma reserva.
            "ObtenerPlanDocumentalTecQuery",
            "ObtenerResumenFacturacionQuery",
            "ObtenerSolicitudDerechoInteresadoQuery",
            "ObtenerSolicitudesPurgaQuery",
            "ObtenerTarifasClienteQuery",
            "PrevisualizarImportacionMaestraCommand",
            "ProgramarPurgaCommand",
            "ProponerContactoSeguridadCommand",
            "ProrrogarSolicitudDerechoCommand",
            "ReactivarConexionCommand",
            "RechazarContactoSeguridadCommand",
            "RegistrarHistorialImportacionCommand",
            "RepararMarcaHuecoCommand",
            "ResolverDestinatariosAvisoSeguridadQuery",
            "ResolverSolicitudDerechoCommand",
            "RestablecerLecturaTenantTceCommand",
            "RetirarConexionPlataformaCaeCommand",
            "RetirarTrabajadorContratoAccesoCommand",
            "RevocarCapacidadTenantCommand",
            "RevocarClaveApiCommand",
            "RevocarClaveApiDeMiOrganizacionCommand",
            "RevocarConsentimientoLecturaCommand",
            "RevocarLecturaTenantTceCommand",
            "SolicitarExportacionCompletaCommand",
            // Demo Inbound P2: la subida del Tenant TEC a un requerimiento es AutorizacionesLectura, como su Query.
            "SubirDocumentoRequerimientoTecCommand",
            "SubirFormularioCentroTecCommand",
            // IN-43a2: la declaración del Tenant TEC tiene la misma área que la subida de documentos.
            "DeclararPerfilTrabajadorCommand",
            "TieneAutorizacionLecturaConcedidaQuery",
            // Bloqueo de usabilidad n.º 4 (opción A): el gate del grupo «Mis Clientes» por contrato de acceso vinculado queda
            // fuera del encargo no pleno como el resto del área AutorizacionesLectura, igual que el gate al que sustituye.
            "TieneContratoAccesoVinculadoQuery",
            "ValidarContactoSeguridadCommand",
            "VerificarIdentidadSolicitudDerechoCommand",
        ];

        private static string NombreCorto(Type t) => t.FullName![(t.Namespace!.Length + 1)..];

        private static bool ExcluyeSinInicializar(Type t) =>
            ActosExcluidosDelEncargo.Excluye(RuntimeHelpers.GetUninitializedObject(t));

        [Fact]
        public void El_conjunto_excluido_es_identico_al_congelado_de_main()
        {
            Peticiones.Should().HaveCountGreaterThan(300, "control positivo: el detector ve las peticiones de Application");
            Peticiones.Select(NombreCorto).Should().OnlyHaveUniqueItems(
                "la lista congelada identifica cada petición por su nombre sin espacio de nombres");

            Peticiones.Where(ExcluyeSinInicializar).Select(NombreCorto).Should().BeEquivalentTo(ExcluidasCongeladas,
                "M0c cambia cómo se resuelve el área, no qué queda excluido; una petición nueva excluida o una que deja "
                + "de estarlo es una decisión (D-8) que se escribe aquí en el mismo commit");
        }

        private const string RutaListaCongelada = "tests/CaeManager.Architecture.Tests/Datos/AreasDelEncargoCongeladas.txt";

        private static List<string> LeerListaCongelada() =>
            File.ReadAllLines(Path.Combine(RaizDelRepositorio(), RutaListaCongelada))
                .Where(l => l.Length > 0 && !l.StartsWith('#'))
                .ToList();

        /// <summary>
        /// <b>El área resuelta de cada petición de <c>src</c>, permitidas incluidas, es la congelada</b> (Codex r1, #2241).
        /// Es el segundo instrumento: el primero es la <see cref="AreaDelEncargoAttribute"/> de la petición, en <c>src</c>,
        /// y <see cref="La_lista_congelada_no_puede_cambiar_un_area_sin_cambiar_la_marca"/> exige que coincidan.
        /// Una petición nueva, una que desaparece o un cambio de área dan rojo hasta que alguien la clasifique a conciencia
        /// en los dos sitios. Si da rojo, el área actual de cada petición queda en
        /// <c>%TEMP%\AreasDelEncargoCongeladas.actual.txt</c>.
        /// </summary>
        [Fact]
        public void El_area_de_cada_peticion_es_la_congelada()
        {
            var actual = Peticiones
                .Select(p => $"{NombreCorto(p)}\t{ActosExcluidosDelEncargo.AreaDe(p) ?? "(sin área)"}")
                .Order(StringComparer.Ordinal)
                .ToList();
            var congelada = LeerListaCongelada();

            if (!actual.SequenceEqual(congelada))
                File.WriteAllLines(Path.Combine(Path.GetTempPath(), "AreasDelEncargoCongeladas.actual.txt"), actual);
            congelada.Should().HaveCountGreaterThan(300, "control positivo: la lista congelada se lee");

            actual.Except(congelada).Should().BeEmpty(
                "una petición nueva o con otra área se clasifica a conciencia en " + RutaListaCongelada + " (D-8)");
            congelada.Except(actual).Should().BeEmpty("una petición que desaparece o cambia de área se retira de la lista");
            congelada.Should().BeInAscendingOrder(StringComparer.Ordinal, "la lista va ordenada para que el diff sea legible");
        }

        /// <summary>
        /// El área que <c>src</c> declara para una petición: su marca o, sin ella, la marca más cercana de su cadena de
        /// tipos base. <c>null</c> si no tiene ninguna. No usa <see cref="ActosExcluidosDelEncargo.AreaDe(Type)"/>: es el
        /// instrumento independiente contra el que se comprueba.
        /// </summary>
        private static string? Declarada(Type p) => Cadena(p).Select(Marca).FirstOrDefault(a => a is not null);

        /// <summary>Las líneas de una lista que no coinciden con el área declarada en <c>src</c> para su petición.</summary>
        private static List<string> DiferenciasConLoDeclarado(IEnumerable<string> lista)
        {
            var declaradas = Peticiones.ToDictionary(NombreCorto, p => Declarada(p) ?? "(sin área)", StringComparer.Ordinal);
            return lista
                .Select(l => l.Split('\t'))
                .Where(c => c.Length != 2 || !declaradas.TryGetValue(c[0], out var area) || area != c[1])
                .Select(c => string.Join('\t', c))
                .ToList();
        }

        /// <summary>
        /// <b>Codex r2 (#2241): regenerar la lista congelada no puede aceptar un cambio de área.</b> El área ya no sale de la
        /// carpeta en ejecución: sale de la marca de la petición, que vive en su propio fichero y viaja con el tipo si
        /// cambia de espacio de nombres. Este test exige que toda petición concreta de <c>src</c> lleve la marca directa o
        /// la herede de una base marcada, que la marca nombre un área permitida o excluida, y que la lista congelada diga
        /// lo mismo: una lista con otra área para una petición existente da rojo mientras no cambie también la marca.
        /// </summary>
        [Fact]
        public void La_lista_congelada_no_puede_cambiar_un_area_sin_cambiar_la_marca()
        {
            Peticiones.Where(p => Declarada(p) is null).Select(p => p.FullName).Should().BeEmpty(
                "toda petición de src lleva [AreaDelEncargo] directa o la hereda de una base marcada");
            Peticiones.Where(p => Cadena(p).Select(Marca).Any(a => a is not null && !EsAreaClasificada(a)))
                .Select(p => p.FullName).Should().BeEmpty("una marca nombra un área clasificada");

            Peticiones.Where(p => ActosExcluidosDelEncargo.AreaDe(p) != Declarada(p)).Select(p => p.FullName).Should().BeEmpty(
                "el área resuelta de cada petición de src es la declarada (hoy ninguna hereda un área más restrictiva)");

            var congelada = LeerListaCongelada();
            congelada.Should().HaveCountGreaterThan(300, "control positivo: la lista congelada se lee");
            DiferenciasConLoDeclarado(congelada).Should().BeEmpty(
                "la lista congelada dice, para cada petición, el área que declara src; cambiarla exige cambiar la marca");

            // Sensibilidad: el caso de Codex r2. ObtenerCentroPorIdQuery lleva «Centros»; si su lista dijese «Empresas»
            // (lo que daría la carpeta tras moverla de Centros a Empresas), el test da rojo porque la marca dice «Centros».
            var centro = Peticiones.Single(p => p.Name == "ObtenerCentroPorIdQuery");
            Marca(centro).Should().Be("Centros");
            var linea = $"{NombreCorto(centro)}\tCentros";
            congelada.Should().Contain(linea);
            DiferenciasConLoDeclarado(congelada.Select(l => l == linea ? $"{NombreCorto(centro)}\tEmpresas" : l))
                .Should().ContainSingle().Which.Should().Be($"{NombreCorto(centro)}\tEmpresas");
        }

        /// <summary>
        /// Control del inventario: los ensamblados recorridos son exactamente los proyectos de <c>src</c> en disco, y el
        /// detector ve las peticiones de Application. Hoy no hay peticiones fuera de Application; si aparece una, entra en
        /// la lista congelada como cualquier otra.
        /// </summary>
        [Fact]
        public void El_inventario_recorre_todos_los_ensamblados_de_src()
        {
            var proyectos = Directory.GetFiles(Path.Combine(RaizDelRepositorio(), "src"), "*.csproj", SearchOption.AllDirectories)
                .Select(Path.GetFileNameWithoutExtension)
                .ToList();
            proyectos.Should().NotBeEmpty();
            EnsambladosDeSrc.Should().BeEquivalentTo(proyectos, "un proyecto nuevo de src se añade a EnsambladosDeSrc");

            Peticiones.Where(p => p.Assembly == typeof(ActosExcluidosDelEncargo).Assembly).Should().HaveCountGreaterThan(300);
            Peticiones.Where(p => p.Assembly != typeof(ActosExcluidosDelEncargo).Assembly).Select(p => p.FullName)
                .Should().BeEmpty("hoy todas las peticiones viven en Application; la primera de otro ensamblado se anota aquí");
        }

        private static string RaizDelRepositorio()
        {
            var actual = new DirectoryInfo(AppContext.BaseDirectory);
            while (actual is not null && !File.Exists(Path.Combine(actual.FullName, "CaeManager.slnx")))
                actual = actual.Parent;
            return actual?.FullName
                   ?? throw new InvalidOperationException("No se encontró CaeManager.slnx subiendo desde " + AppContext.BaseDirectory);
        }

        [Fact]
        public void Cada_peticion_Inbound_lleva_su_area_en_el_tipo_y_su_exclusion_queda_fijada()
        {
            var registro = RegistroDeModulos.Versionado();
            var inbound = Peticiones.Where(p => registro.Clasificar(p)?.Modulo == Modulo.Inbound).ToList();
            inbound.Should().HaveCountGreaterThan(20,
                "control positivo: ContratosAcceso, AutorizacionesLectura y CatalogoBase tienen peticiones Inbound");

            inbound.Should().OnlyContain(p => Marca(p) != null,
                "una petición Inbound declara su área en el tipo; M1 la movió a CaeManager.Application.Inbound.*");
            inbound.Where(ExcluyeSinInicializar).Select(NombreCorto).Should().BeEquivalentTo(
                inbound.Select(NombreCorto).Intersect(ExcluidasCongeladas),
                "la exclusión de cada petición Inbound es la congelada");
            inbound.Where(p => Marca(p) == "AutorizacionesLectura").Should().NotBeEmpty()
                .And.OnlyContain(p => ExcluyeSinInicializar(p),
                    "las autorizaciones de lectura están excluidas enteras del encargo no pleno");
        }

        /// <summary>
        /// Llevan la marca todas las peticiones (decisión A, ronda 3); aquí se fija además, como piso, que no falte en las de
        /// un área excluida entera (lo que más cuesta abrir por accidente) ni en los
        /// módulos Inbound y Facturación (lo que ADR-013 prevé mover). La marca coincide con su carpeta de área
        /// (<see cref="CarpetaDeArea"/>, que salta el segmento de módulo: tras M1, <c>Inbound.ContratosAcceso</c> es la
        /// carpeta <c>ContratosAcceso</c>); cuando el espacio de nombres no da un área clasificada, manda la marca. Si una
        /// petición marcada acaba en la carpeta de otra área clasificada, este test se pone en rojo: es una
        /// reclasificación y se decide, no se hereda de la carpeta.
        /// </summary>
        [Fact]
        public void Las_peticiones_que_deben_llevar_la_marca_la_llevan_y_coincide_con_su_carpeta()
        {
            var registro = RegistroDeModulos.Versionado();
            var obligadas = Peticiones
                .Where(p => CarpetaDeArea(p) is { } a && ActosExcluidosDelEncargo.AreasExcluidas.Contains(a)
                            || registro.Clasificar(p)?.Modulo is Modulo.Inbound or Modulo.Facturacion)
                .ToList();
            obligadas.Should().HaveCountGreaterThan(60, "control positivo: siete áreas excluidas y los módulos Inbound y Facturación");

            obligadas.Where(p => Marca(p) is null).Select(p => p.FullName).Should().BeEmpty(
                "estas peticiones declaran su área con [AreaDelEncargo(\"…\")] en el tipo");

            var marcadas = Peticiones.Where(p => Marca(p) != null).ToList();
            marcadas.Should().OnlyContain(p => ActosExcluidosDelEncargo.AreasExcluidas.Contains(Marca(p)!)
                                               || ActosExcluidosDelEncargo.AreasPermitidas.Contains(Marca(p)!),
                "la marca nombra un área clasificada; una que no lo está deja la petición sin área y excluida");
            var enCarpetaDeArea = marcadas
                .Where(p => CarpetaDeArea(p) is { } a
                            && (ActosExcluidosDelEncargo.AreasExcluidas.Contains(a) || ActosExcluidosDelEncargo.AreasPermitidas.Contains(a)))
                .ToList();
            enCarpetaDeArea.Where(p => registro.Clasificar(p)?.Modulo == Modulo.Inbound).Should().NotBeEmpty(
                "control positivo: las peticiones Inbound movidas siguen en una carpeta de área clasificada");
            enCarpetaDeArea
                .Where(p => CarpetaDeArea(p) != Marca(p))
                .Select(p => p.FullName).Should().BeEmpty(
                    "una petición en la carpeta de un área clasificada lleva esa misma área en la marca");
            marcadas.Should().OnlyContain(p => ActosExcluidosDelEncargo.AreaDe(p) == Marca(p), "la marca manda sobre la carpeta");
        }

        /// <summary>
        /// Movimiento simulado: la misma petición, con la misma marca, antes y después de M1. Con la regla anterior la
        /// excluida movida habría quedado abierta (área «Inbound»); con la de M0c da lo mismo en los dos sitios.
        /// </summary>
        [Fact]
        public void Mover_una_peticion_de_carpeta_no_cambia_si_queda_excluida()
        {
            var excluidaAntes = typeof(CaeManager.Application.AutorizacionesLectura.SimulacionM0c.PeticionExcluidaSimulada);
            var excluidaDespues = typeof(CaeManager.Application.Inbound.AutorizacionesLectura.SimulacionM0c.PeticionExcluidaSimulada);
            var permitidaAntes = typeof(CaeManager.Application.ContratosAcceso.SimulacionM0c.PeticionPermitidaSimulada);
            var permitidaDespues = typeof(CaeManager.Application.Inbound.ContratosAcceso.SimulacionM0c.PeticionPermitidaSimulada);

            // Control de sensibilidad: con la regla anterior (el espacio de nombres) la movida tendría área «Inbound»,
            // que no está excluida.
            Carpeta(excluidaDespues).Should().Be("Inbound");
            ActosExcluidosDelEncargo.AreasExcluidas.Should().NotContain("Inbound");
            // La carpeta de área salta el módulo: la movida sigue en la carpeta de su marca.
            CarpetaDeArea(excluidaDespues).Should().Be("AutorizacionesLectura");
            CarpetaDeArea(excluidaAntes).Should().Be("AutorizacionesLectura");

            ActosExcluidosDelEncargo.AreaDe(excluidaAntes).Should().Be("AutorizacionesLectura");
            ActosExcluidosDelEncargo.AreaDe(excluidaDespues).Should().Be("AutorizacionesLectura");
            ExcluyeSinInicializar(excluidaAntes).Should().BeTrue();
            ExcluyeSinInicializar(excluidaDespues).Should().BeTrue("moverla no la abre");

            ActosExcluidosDelEncargo.AreaDe(permitidaAntes).Should().Be("ContratosAcceso");
            ActosExcluidosDelEncargo.AreaDe(permitidaDespues).Should().Be("ContratosAcceso");
            ExcluyeSinInicializar(permitidaAntes).Should().BeFalse();
            ExcluyeSinInicializar(permitidaDespues).Should().BeFalse("moverla no la cierra");
        }

        /// <summary>
        /// Falla cerrado: una petición sin área resuelta queda excluida, nunca abierta en silencio. Además
        /// <c>AreasClasificadasParaElEncargoTests</c> pone en rojo el commit que la crea en Application.
        /// </summary>
        [Fact]
        public void Una_peticion_sin_area_resuelta_queda_excluida()
        {
            var sinMarcaAntes = typeof(CaeManager.Application.ContratosAcceso.SimulacionM0c.PeticionSinMarcaSimulada);
            var sinMarcaMovida = typeof(CaeManager.Application.Inbound.ContratosAcceso.SimulacionM0c.PeticionSinMarcaSimulada);

            // Desde la ronda 3 (Codex r2) la carpeta no da área: sin marca, tampoco en la carpeta de un área permitida.
            // Control: con la regla anterior la primera habría sido «ContratosAcceso».
            Carpeta(sinMarcaAntes).Should().Be("ContratosAcceso");
            ActosExcluidosDelEncargo.AreasPermitidas.Should().Contain("ContratosAcceso");
            ActosExcluidosDelEncargo.AreaDe(sinMarcaAntes).Should().BeNull("sin marca, la carpeta no da área");
            ExcluyeSinInicializar(sinMarcaAntes).Should().BeTrue("sin área, falla cerrado");

            ActosExcluidosDelEncargo.AreaDe(sinMarcaMovida).Should().BeNull("«Inbound» es un módulo, no un área");
            ExcluyeSinInicializar(sinMarcaMovida).Should().BeTrue("sin área, falla cerrado");

            ActosExcluidosDelEncargo.AreaDe(typeof(PeticionConAreaInexistente)).Should().BeNull();
            ExcluyeSinInicializar(typeof(PeticionConAreaInexistente)).Should().BeTrue("una marca con un área no clasificada no abre nada");

            ActosExcluidosDelEncargo.AreaDe(typeof(PeticionFueraDeApplication)).Should().BeNull();
            ExcluyeSinInicializar(typeof(PeticionFueraDeApplication)).Should().BeTrue("fuera de la raíz y sin marca no hay área");
        }

        [Fact]
        public void Ningun_segmento_de_modulo_se_clasifica_como_area()
        {
            // «Facturacion» es a la vez módulo (D-M1) y área excluida entera: lo excluido no abre nada.
            var clasificadas = ActosExcluidosDelEncargo.AreasPermitidas.Concat(ActosExcluidosDelEncargo.AreasExcluidas).ToList();
            clasificadas.Should().NotContain(["Inbound", "Outbound", "Nucleo", "Composicion"],
                "clasificar un módulo como área abriría de golpe lo que se mueva a él (ADR-013 § 5, corrección A-3)");
        }

        /// <summary>
        /// Una petición que deriva de otra petición tiene la misma área resuelta que su base o queda excluida: nunca
        /// menos restringida que la base. Hoy puede no haber ninguna en Application; los tipos sintéticos de abajo
        /// prueban que la regla y este predicado distinguen los casos.
        /// </summary>
        [Fact]
        public void Toda_peticion_derivada_de_otra_tiene_el_area_de_su_base_o_queda_excluida()
        {
            var derivadas = TiposDeSrc
                .Where(t => t is { IsInterface: false, IsGenericTypeDefinition: false }
                            && EsPeticion(t)
                            && t.BaseType is { } b && EsPeticion(b))
                .ToList();

            derivadas.Where(p => !HeredaSinAbrirse(p)).Select(p => p.FullName).Should().BeEmpty(
                "una petición derivada no puede quedar menos restringida que su base");

            // Sensibilidad del predicado: una derivada de una base permitida que declara otra área permitida lo incumple.
            HeredaSinAbrirse(typeof(CaeManager.Application.Centros.SimulacionM0c.DerivadaConOtraAreaSimulada)).Should().BeFalse();
            HeredaSinAbrirse(typeof(CaeManager.Application.ContratosAcceso.SimulacionM0c.DerivadaDeExcluidaSimulada)).Should().BeTrue();
            HeredaSinAbrirse(typeof(CaeManager.Application.Inbound.ContratosAcceso.SimulacionM0c.DerivadaDePermitidaSimulada)).Should().BeTrue();
        }

        /// <summary>
        /// Hallazgo de Codex r1 (#2241): la marca de la base no se hereda sola (<c>Inherited = false</c>), y con la regla
        /// de c24529cfe una derivada de una excluida, declarada en un área permitida, quedaba permitida.
        /// </summary>
        [Fact]
        public void Una_peticion_derivada_de_una_excluida_queda_excluida_aunque_declare_un_area_permitida()
        {
            var baseExcluida = typeof(CaeManager.Application.AutorizacionesLectura.SimulacionM0c.PeticionBaseExcluidaSimulada);
            var derivada = typeof(CaeManager.Application.ContratosAcceso.SimulacionM0c.DerivadaDeExcluidaSimulada);
            var derivadaSinMarca = typeof(CaeManager.Application.ContratosAcceso.SimulacionM0c.DerivadaSinMarcaDeExcluidaSimulada);

            // Control de sensibilidad: con la regla de c24529cfe (marca propia, si no la carpeta) las dos derivadas tendrían
            // un área permitida.
            Marca(derivada).Should().Be("ContratosAcceso");
            Marca(derivadaSinMarca).Should().BeNull();
            Carpeta(derivadaSinMarca).Should().Be("ContratosAcceso");
            ActosExcluidosDelEncargo.AreasPermitidas.Should().Contain("ContratosAcceso");
            ExcluyeSinInicializar(baseExcluida).Should().BeTrue();

            ActosExcluidosDelEncargo.AreaDe(derivada).Should().Be("AutorizacionesLectura", "prevalece la exclusión de la base");
            ActosExcluidosDelEncargo.AreaDe(derivadaSinMarca).Should().Be("AutorizacionesLectura");
            ExcluyeSinInicializar(derivada).Should().BeTrue("una derivada nunca queda menos restringida que su base");
            ExcluyeSinInicializar(derivadaSinMarca).Should().BeTrue();

            // Base sin área resuelta: la derivada tampoco la tiene y falla cerrado.
            var derivadaDeSinArea = typeof(CaeManager.Application.ContratosAcceso.SimulacionM0c.DerivadaDeBaseSinAreaSimulada);
            Marca(derivadaDeSinArea).Should().Be("ContratosAcceso");
            ActosExcluidosDelEncargo.AreaDe(derivadaDeSinArea).Should().BeNull();
            ExcluyeSinInicializar(derivadaDeSinArea).Should().BeTrue();
        }

        /// <summary>
        /// Control positivo: heredar de una base permitida no excluye nada; sin marca propia, la derivada toma la marca más
        /// cercana de la cadena, así que moverla a <c>Inbound.*</c> no la deja sin área.
        /// </summary>
        [Fact]
        public void Una_peticion_derivada_de_una_permitida_sigue_permitida()
        {
            var derivada = typeof(CaeManager.Application.Inbound.ContratosAcceso.SimulacionM0c.DerivadaDePermitidaSimulada);

            Marca(derivada).Should().BeNull();
            Carpeta(derivada).Should().Be("Inbound");
            ActosExcluidosDelEncargo.AreaDe(derivada).Should().Be("ContratosAcceso", "la marca más cercana es la de la base");
            ExcluyeSinInicializar(derivada).Should().BeFalse();
        }

        /// <summary>
        /// Revisión puente de la ronda 2: la exclusión de una base pasa por cadenas de varios niveles, por bases que no son
        /// peticiones y no se abre con la marca heredada de una base permitida cuando la carpeta propia está excluida.
        /// </summary>
        [Fact]
        public void La_exclusion_de_la_base_pasa_por_toda_la_cadena_y_por_bases_que_no_son_peticiones()
        {
            // D : M : B, con B excluida y M intermedia sin marca, en carpeta permitida: sin recursión, M sería ContratosAcceso.
            var intermedia = typeof(CaeManager.Application.ContratosAcceso.SimulacionM0c.IntermediaSinMarcaDeExcluidaSimulada);
            var tercerNivel = typeof(CaeManager.Application.ContratosAcceso.SimulacionM0c.TercerNivelDeExcluidaSimulada);
            Marca(intermedia).Should().BeNull();
            Carpeta(intermedia).Should().Be("ContratosAcceso");
            ActosExcluidosDelEncargo.AreaDe(tercerNivel).Should().Be("AutorizacionesLectura");
            ExcluyeSinInicializar(tercerNivel).Should().BeTrue();

            // Base que no es petición con la marca de un área excluida.
            var deNoPeticion = typeof(CaeManager.Application.ContratosAcceso.SimulacionM0c.DerivadaDeBaseNoPeticionExcluidaSimulada);
            EsPeticion(deNoPeticion.BaseType!).Should().BeFalse();
            Marca(deNoPeticion).Should().Be("ContratosAcceso");
            ActosExcluidosDelEncargo.AreaDe(deNoPeticion).Should().Be("Facturacion");
            ExcluyeSinInicializar(deNoPeticion).Should().BeTrue();

            // Sin marca propia, en la carpeta de un área excluida, con base permitida marcada. Desde la ronda 3 (Codex r2)
            // la carpeta no cuenta en ejecución: toma el área de su base, nunca una menos restringida. Que no llegue así a
            // src lo impiden la obligación de marca en las carpetas excluidas
            // (Las_peticiones_que_deben_llevar_la_marca_la_llevan_y_coincide_con_su_carpeta) y la de que toda petición
            // lleve marca (Toda_peticion_no_generica_abierta_de_src_lleva_la_marca_directa_o_la_hereda_de_una_base_marcada).
            var enCarpetaExcluida = typeof(CaeManager.Application.Facturacion.SimulacionM0c.DerivadaEnCarpetaExcluidaSimulada);
            ActosExcluidosDelEncargo.AreasExcluidas.Should().Contain("Facturacion");
            Carpeta(enCarpetaExcluida).Should().Be("Facturacion");
            Marca(enCarpetaExcluida).Should().BeNull();
            ActosExcluidosDelEncargo.AreaDe(enCarpetaExcluida.BaseType!).Should().Be("ContratosAcceso");
            ActosExcluidosDelEncargo.AreaDe(enCarpetaExcluida).Should().Be("ContratosAcceso", "el área de su base, no la de su carpeta");
        }

        /// <summary>
        /// <see cref="ActosExcluidosDelEncargo.PeticionesExcluidas"/> va por tipo: una derivada de una de ellas también queda
        /// excluida. Hoy no tienen derivadas reales; lo que se comprueba es la cadena entera de cada petición.
        /// </summary>
        [Fact]
        public void Una_peticion_que_hereda_de_una_excluida_por_tipo_queda_excluida()
        {
            ActosExcluidosDelEncargo.PeticionesExcluidas.Should().HaveCountGreaterThan(15, "control positivo: la lista se ve");

            Peticiones
                .Where(p => Cadena(p).Any(ActosExcluidosDelEncargo.PeticionesExcluidas.Contains))
                .Where(p => !ExcluyeSinInicializar(p))
                .Select(p => p.FullName).Should().BeEmpty("ninguna derivada de una petición excluida por tipo queda abierta");

            // Sintética: deriva de una excluida por tipo (no sellada) y declara otra área permitida. Ni su área ni la de la
            // base están excluidas: solo la cadena de tipos la deja fuera. Con la comparación por tipo exacto quedaba abierta.
            var derivada = typeof(CaeManager.Application.ContratosAcceso.SimulacionM0c.DerivadaDeExcluidaPorTipoSimulada);
            var baseExcluida = typeof(CaeManager.Application.Integraciones.Commands.RepararMarcaHueco.RepararMarcaHuecoCommand);
            ActosExcluidosDelEncargo.PeticionesExcluidas.Should().Contain(baseExcluida).And.NotContain(derivada);
            ActosExcluidosDelEncargo.AreaDe(baseExcluida).Should().Be("Integraciones");
            ActosExcluidosDelEncargo.AreaDe(derivada).Should().Be("ContratosAcceso");
            ActosExcluidosDelEncargo.AreasExcluidas.Should().NotContain(["Integraciones", "ContratosAcceso"]);
            ExcluyeSinInicializar(derivada).Should().BeTrue("una derivada nunca queda menos restringida que su base");
        }

        /// <summary>
        /// Una petición genérica abierta no se instancia en el test del conjunto congelado; si alguna vez existe, su área se
        /// declara en la definición. Hoy no hay ninguna: el recuento lo fija para que la primera sea una decisión visible.
        /// </summary>
        [Fact]
        public void Ninguna_peticion_generica_abierta_queda_sin_marca()
        {
            var genericasAbiertas = TiposDeSrc
                .Where(t => t is { IsInterface: false, IsGenericTypeDefinition: true } && EsPeticion(t))
                .ToList();

            genericasAbiertas.Where(t => !t.IsAbstract && Marca(t) is null).Select(t => t.FullName).Should().BeEmpty(
                "una petición genérica declara su área con [AreaDelEncargo(\"…\")] en la definición");
            genericasAbiertas.Select(t => t.FullName).Should().BeEmpty(
                "hoy no hay peticiones genéricas abiertas en src; la primera se clasifica y se anota aquí");
        }

        /// <summary>
        /// <b>Ronda 3, decisión A (#2241): el área vive en la propia petición.</b> Toda petición no genérica abierta de
        /// <c>src</c> —concreta o abstracta— lleva <see cref="AreaDelEncargoAttribute"/> directa o la hereda de una base
        /// marcada. Sin marca no hay área y la petición queda excluida; este test pone el commit en rojo antes. No hay tabla
        /// central <c>typeof</c>: referenciaba Outbound desde el Núcleo y rompía el ratchet de M0b.
        /// </summary>
        [Fact]
        public void Toda_peticion_no_generica_abierta_de_src_lleva_la_marca_directa_o_la_hereda_de_una_base_marcada()
        {
            var peticiones = TiposDeSrc
                .Where(t => t is { IsInterface: false, IsGenericTypeDefinition: false } && EsPeticion(t))
                .Where(t => t.Namespace is not null && !t.Namespace.StartsWith("CaeManager.Application.SimulacionM0c", StringComparison.Ordinal))
                .ToList();
            peticiones.Should().HaveCountGreaterThan(300, "control positivo: el detector ve las peticiones de src");

            peticiones.Where(t => Cadena(t).All(b => Marca(b) is null)).Select(t => t.FullName).Should().BeEmpty(
                "cada petición declara su área con [AreaDelEncargo(\"…\")] en su propio fichero, o la hereda de una base marcada");

            // Sensibilidad: la regla distingue una petición sin marca (sintética) de una marcada.
            Cadena(typeof(CaeManager.Application.ContratosAcceso.SimulacionM0c.PeticionSinMarcaSimulada)).All(b => Marca(b) is null)
                .Should().BeTrue();
            Cadena(typeof(CaeManager.Application.ContratosAcceso.SimulacionM0c.PeticionPermitidaSimulada)).All(b => Marca(b) is null)
                .Should().BeFalse();
        }

        /// <summary>
        /// Revisión puente de la ronda 3 (BAJA): <c>ExclusionesDelEncargoStreamBehavior</c> corre fuera de
        /// <c>SerializacionAccesoDatosBehavior</c> (los flujos no pasan por esa puerta). Hoy es inocuo porque el único flujo
        /// está permitido y el behavior comprueba la lista antes de consultar el encargo; la primera petición de flujo
        /// excluida tendría que resolver el encargo dentro de la puerta. Este test lo hace visible: ninguna petición de
        /// flujo de <c>src</c> queda excluida hasta que el behavior lo haga.
        /// </summary>
        [Fact]
        public void Ninguna_peticion_de_flujo_de_src_queda_excluida_mientras_el_behavior_de_flujo_no_resuelva_el_encargo_dentro_de_la_puerta()
        {
            var flujo = Peticiones.Where(p => p.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IStreamRequest<>)))
                .ToList();
            flujo.Select(NombreCorto).Should().Contain("ObtenerMiTrabajoPorPartesQuery", "control positivo: el detector ve el flujo de Mi trabajo");

            flujo.Where(ExcluyeSinInicializar).Select(p => p.FullName).Should().BeEmpty(
                "el behavior de flujo resuelve el encargo fuera de SerializacionAccesoDatosBehavior; la primera petición de flujo "
                + "excluida exige moverlo dentro de la puerta (ver ExclusionesDelEncargoStreamBehavior)");
        }

        private static bool EsAreaClasificada(string area) =>
            ActosExcluidosDelEncargo.AreasExcluidas.Contains(area) || ActosExcluidosDelEncargo.AreasPermitidas.Contains(area);

        private static IEnumerable<Type> Cadena(Type t)
        {
            for (var actual = t; actual is not null; actual = actual.BaseType)
                yield return actual;
        }

        /// <summary>
        /// Excluida por su tipo, sin instanciarla (vale también para una base abstracta): lo mismo que
        /// <see cref="ActosExcluidosDelEncargo.Excluye"/> salvo la variante por instancia del registro de auditoría.
        /// </summary>
        private static bool ExcluidaPorTipo(Type t) =>
            ActosExcluidosDelEncargo.AreaDe(t) is not { } area
            || ActosExcluidosDelEncargo.AreasExcluidas.Contains(area)
            || Cadena(t).Any(ActosExcluidosDelEncargo.PeticionesExcluidas.Contains);

        private static bool HeredaSinAbrirse(Type derivada) =>
            derivada.BaseType is not { } b
            || ActosExcluidosDelEncargo.AreaDe(derivada) == ActosExcluidosDelEncargo.AreaDe(b)
            || ExcluidaPorTipo(derivada);

        private static string? Marca(Type t) =>
            t.GetCustomAttributes(typeof(AreaDelEncargoAttribute), inherit: false).Cast<AreaDelEncargoAttribute>().SingleOrDefault()?.Area;

        [AreaDelEncargo("NoEsUnArea")]
        private sealed record PeticionConAreaInexistente : IRequest;

        private sealed record PeticionFueraDeApplication : IRequest;
    }
}

// Tipos sintéticos del movimiento simulado: la misma petición antes (carpeta de su área) y después de M1
// (CaeManager.Application.Inbound.*). Viven en el ensamblado de tests; los registros de Application y de módulos no los ven.
namespace CaeManager.Application.AutorizacionesLectura.SimulacionM0c
{
    [AreaDelEncargo("AutorizacionesLectura")]
    public sealed record PeticionExcluidaSimulada : IRequest;

    /// <summary>Base excluida por área, no sellada, para las derivadas sintéticas.</summary>
    [AreaDelEncargo("AutorizacionesLectura")]
    public record PeticionBaseExcluidaSimulada : IRequest;
}

namespace CaeManager.Application.SinAreaM0c.SimulacionM0c
{
    /// <summary>Base sin marca fuera de un área clasificada: sin área resuelta.</summary>
    public record PeticionBaseSinAreaSimulada : IRequest;
}

namespace CaeManager.Application.Facturacion.SimulacionM0c
{
    /// <summary>Sin marca propia en la carpeta de un área excluida, derivada de una base permitida marcada.</summary>
    public sealed record DerivadaEnCarpetaExcluidaSimulada : CaeManager.Application.ContratosAcceso.SimulacionM0c.PeticionBasePermitidaSimulada;
}

namespace CaeManager.Application.Centros.SimulacionM0c
{
    /// <summary>Incumple la regla de herencia: base permitida en «ContratosAcceso», derivada en otra área permitida.</summary>
    [AreaDelEncargo("Centros")]
    public sealed record DerivadaConOtraAreaSimulada : CaeManager.Application.ContratosAcceso.SimulacionM0c.PeticionBasePermitidaSimulada;
}

namespace CaeManager.Application.Inbound.AutorizacionesLectura.SimulacionM0c
{
    [AreaDelEncargo("AutorizacionesLectura")]
    public sealed record PeticionExcluidaSimulada : IRequest;
}

namespace CaeManager.Application.ContratosAcceso.SimulacionM0c
{
    [AreaDelEncargo("ContratosAcceso")]
    public sealed record PeticionPermitidaSimulada : IRequest;

    public sealed record PeticionSinMarcaSimulada : IRequest;

    /// <summary>Base permitida, no sellada, para las derivadas sintéticas.</summary>
    [AreaDelEncargo("ContratosAcceso")]
    public record PeticionBasePermitidaSimulada : IRequest;

    // Hallazgo de Codex r1 (#2241): derivadas de una excluida declaradas en un área permitida.
    [AreaDelEncargo("ContratosAcceso")]
    public sealed record DerivadaDeExcluidaSimulada : CaeManager.Application.AutorizacionesLectura.SimulacionM0c.PeticionBaseExcluidaSimulada;

    public sealed record DerivadaSinMarcaDeExcluidaSimulada : CaeManager.Application.AutorizacionesLectura.SimulacionM0c.PeticionBaseExcluidaSimulada;

    [AreaDelEncargo("ContratosAcceso")]
    public sealed record DerivadaDeBaseSinAreaSimulada : CaeManager.Application.SinAreaM0c.SimulacionM0c.PeticionBaseSinAreaSimulada;

    public record IntermediaSinMarcaDeExcluidaSimulada : CaeManager.Application.AutorizacionesLectura.SimulacionM0c.PeticionBaseExcluidaSimulada;

    [AreaDelEncargo("ContratosAcceso")]
    public sealed record TercerNivelDeExcluidaSimulada : IntermediaSinMarcaDeExcluidaSimulada;

    /// <summary>Base que no es petición, marcada con un área excluida.</summary>
    [AreaDelEncargo("Facturacion")]
    public abstract record BaseNoPeticionExcluidaSimulada;

    [AreaDelEncargo("ContratosAcceso")]
    public sealed record DerivadaDeBaseNoPeticionExcluidaSimulada : BaseNoPeticionExcluidaSimulada, IRequest;

    [AreaDelEncargo("ContratosAcceso")]
    public sealed record DerivadaDeExcluidaPorTipoSimulada()
        : CaeManager.Application.Integraciones.Commands.RepararMarcaHueco.RepararMarcaHuecoCommand(Guid.Empty);
}

namespace CaeManager.Application.Inbound.ContratosAcceso.SimulacionM0c
{
    [AreaDelEncargo("ContratosAcceso")]
    public sealed record PeticionPermitidaSimulada : IRequest;

    public sealed record PeticionSinMarcaSimulada : IRequest;

    /// <summary>Control positivo: sin marca propia, en «Inbound», hereda de una permitida y toma su marca.</summary>
    public sealed record DerivadaDePermitidaSimulada : CaeManager.Application.ContratosAcceso.SimulacionM0c.PeticionBasePermitidaSimulada;
}
