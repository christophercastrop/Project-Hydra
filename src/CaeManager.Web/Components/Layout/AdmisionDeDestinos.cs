using System.Security.Claims;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Queries.EsAdministradorPlataforma;
using CaeManager.Application.VistaDemo;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Comunicaciones;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Services;
using CaeManager.Web.Services.Autorizacion;
using MediatR;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace CaeManager.Web.Components.Layout;

/// <summary>
/// Qué destinos de primer nivel ofrece la interfaz FUERA del menú lateral (la paleta Ctrl/Cmd+K y los
/// atajos «g + letra») a quien mira. Es presentación y navegación, nunca autoridad: cada pantalla y
/// cada comando se autorizan por su cuenta. Existe para que el rol Gestor CAE no pulse un destino que
/// la propia interfaz le ofrece y acabe en una pantalla de acceso denegado.
///
/// <para>
/// Se usan los enlaces y subopciones de <see cref="CatalogoMenuLateral.Visibles"/>, salvo las páginas
/// que admiten cualquier sesión y las que tienen roles propios sin entrada en el menú.
/// Una ruta sin regla no se ofrece (falla
/// cerrado): <c>AdmisionDeDestinosTests</c> comprueba que toda ruta de la paleta y de los atajos la
/// tiene y que ninguna admite a un rol que la página deniega.
/// </para>
/// </summary>
public static class AdmisionDeDestinos
{
    /// <summary>Cómo se decide si un destino se ofrece: por un enlace del catálogo, por una subopción, o por roles propios.</summary>
    private sealed record Regla(
        string? EnlaceId = null, string? SubopcionId = null, string? Roles = null, bool SoloAutenticado = false);

    // Las claves son rutas sin barra inicial ni query: lo que devuelve Normalizar.
    private static readonly Dictionary<string, Regla> Reglas = new(StringComparer.OrdinalIgnoreCase)
    {
        // Estas páginas piden sesión incluso si el rol no tiene el grupo del menú (Control de acceso).
        [""] = new(SoloAutenticado: true),
        ["empresas"] = new(SoloAutenticado: true),
        ["subcontratas"] = new(SoloAutenticado: true),
        ["trabajadores"] = new(SoloAutenticado: true),
        ["centros"] = new(SoloAutenticado: true),
        ["documentos"] = new(SoloAutenticado: true),

        // Enlaces del menú: el mismo id, el mismo criterio.
        ["vision-cartera"] = new(EnlaceId: "vision-cartera"),
        ["direccion"] = new(EnlaceId: "dashboard-ejecutivo"),
        ["dashboard-ejecutivo"] = new(EnlaceId: "indicadores-ia-bpo"),
        ["clientes"] = new(EnlaceId: "clientes"),
        ["vehiculos"] = new(EnlaceId: "vehiculos"),
        ["proyectos"] = new(EnlaceId: "proyectos"),
        [CatalogoMenuLateral.RutaMiTrabajo(variosTenants: false)] = new(EnlaceId: "mi-trabajo"),
        ["mi-trabajo"] = new(EnlaceId: "mi-trabajo"),
        ["comunicaciones"] = new(EnlaceId: "comunicaciones"),
        ["gestiones"] = new(EnlaceId: "gestiones"),
        ["visitas"] = new(EnlaceId: "visitas"),
        ["herramientas-pdf"] = new(EnlaceId: "herramientas-pdf"),
        ["incidencias"] = new(EnlaceId: "incidencias"),
        ["plantillas"] = new(EnlaceId: "plantillas"),
        ["alertas"] = new(EnlaceId: "alertas"),
        ["calendario"] = new(EnlaceId: "calendario"),
        ["reportes"] = new(EnlaceId: "reportes"),
        ["facturacion"] = new(EnlaceId: "facturacion"),
        ["configuracion"] = new(EnlaceId: "configuracion"),
        ["auditoria"] = new(EnlaceId: "auditoria"),
        // ObtenerDelegacionesQuery permite también la lectura del equipo del Operador CAE externo.
        ["delegaciones"] = new(EnlaceId: "delegaciones", Roles: $"{Roles.ConEscrituraCsv},{Roles.Consulta}"),

        // Pestañas de sección sin enlace propio: la subopción del catálogo, que a su vez exige ver el enlace padre.
        ["roles"] = new(SubopcionId: "equipo-roles"),

        // Sin entrada en el menú con esta ruta: los roles que exige la página (los vigila el test de paridad).
        ["usuarios"] = new(Roles: CatalogoSeccionesMenu.RolesDeUsuarios),
        ["documentos/subida-masiva"] = new(Roles: $"{Roles.ConEscrituraCsv},{Roles.Consulta}"),
        ["configuracion/claves-api"] = new(Roles: Roles.Administrador),
        ["tipos-documento"] = new(Roles: Roles.Administrador),
        ["importacion"] = new(Roles: Roles.ConCargaMasivaCsv),
        ["integraciones"] = new(Roles: Roles.Administrador),
        ["derechos-interesado"] = new(Roles: Roles.ConEscrituraCsv),
        ["retencion"] = new(Roles: Roles.Administrador),
        ["auditoria-ia"] = new(Roles: Roles.Administrador),

        // Páginas personales: las abre cualquier cuenta con sesión, sea cual sea su rol.
        ["mi-avatar"] = new(SoloAutenticado: true),
        ["mi-firma"] = new(SoloAutenticado: true),

        // Vega exige sesión y la barrera de las páginas de Outbound.
        ["asistente"] = new(SoloAutenticado: true),
    };

    /// <summary>
    /// Rutas de las páginas que el Encargo de administración no abre cuando es no pleno
    /// (<see cref="PaginasExcluidasDelEncargo"/>), aunque el rol efectivo sea Administrador o Dirección CAE. Un
    /// test las compara con esa lista por reflexión: si divergen, falla.
    /// </summary>
    public static IReadOnlyCollection<string> RutasExcluidasDelEncargo { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "configuracion/claves-api", "auditoria", "auditoria-ia", "importacion", "integraciones", "retencion", "roles",
    };

    /// <summary>
    /// El menú del rol Cliente es fijo y mínimo (marcado en <c>NavMenu.razor</c>, no del catálogo): Inicio, Empresas,
    /// Subcontratas, Centros, Trabajadores y Documentos. La paleta ofrece además las páginas personales y Vega.
    /// </summary>
    public static IReadOnlyCollection<string> RutasDelMenuDeCliente { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "", "empresas", "subcontratas", "centros", "trabajadores", "documentos",
    };

    /// <summary>Rutas con regla: el test de cobertura las compara con las de la paleta y las de los atajos.</summary>
    public static IReadOnlyCollection<string> RutasConRegla => Reglas.Keys;

    private static readonly HashSet<string> ListasConFicha = new(StringComparer.OrdinalIgnoreCase)
    {
        "clientes", "empresas", "subcontratas", "centros", "trabajadores", "documentos",
    };

    /// <summary>Lista de Centros de la validación de contratistas; su ficha es <c>inbound/centros/{id}</c>.</summary>
    public const string RutaCentrosDeValidacion = "inbound/centros";

    /// <summary>Ruta sin barra inicial, sin query ni ancla («/documentos?pestana=x» → «documentos»).</summary>
    public static string Normalizar(string ruta) => ruta.Split('?', '#')[0].Trim('/');

    /// <summary>
    /// El predicado «¿se ofrece esta ruta?» para quien describe <paramref name="contexto"/>. Sin contexto
    /// (ninguna sesión que evaluar: solo ocurre en un host sin estado de autenticación en cascada, nunca
    /// en la aplicación) no se filtra nada: la puerta de cada página decide igualmente.
    /// </summary>
    public static Func<string, bool> Predicado(ContextoMenuLateral? contexto)
    {
        if (contexto is null)
            return _ => true;

        var visibles = CatalogoMenuLateral.Visibles(contexto);
        var enlaces = visibles.SelectMany(g => g.Enlaces).Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        var subopciones = CatalogoMenuLateral.SubopcionesVisibles(contexto, visibles)
            .Select(s => s.Subopcion.Id).ToHashSet(StringComparer.Ordinal);
        var autenticado = contexto.Usuario.Identity?.IsAuthenticated == true;

        var rigenExclusiones = PaginasExcluidasDelEncargo.RigenLasExclusiones(contexto.Usuario);
        var esCliente = contexto.Usuario.IsInRole(Roles.Cliente);

        return destino =>
        {
            var ruta = Normalizar(destino);
            const string exportar = "/exportar.xlsx";
            if (ruta.EndsWith(exportar, StringComparison.OrdinalIgnoreCase))
            {
                ruta = ruta[..^exportar.Length];
                if (!ListasConFicha.Contains(ruta)) return false;
                // Solo los endpoints de Outbound añaden este cierre al de su página.
                if (contexto.SoloInboundEnOrigen && (ruta.Equals("clientes", StringComparison.OrdinalIgnoreCase)
                    || ruta.Equals("subcontratas", StringComparison.OrdinalIgnoreCase))) return false;
            }
            if (!autenticado || (contexto.ConPapelInbound && !RutaTrasCambioDeTenant.SeAbreConPapelInbound(ruta)))
                return false;
            if (contexto.OperacionQueYaNoAutoriza && PaginaDeOutboundPorPapelAuthorizationHandler.EsPaginaDeOutbound(RutaTrasCambioDeTenant.PaginaDe(ruta)))
                return false;

            // Las seis fichas exigen sesión. La ficha de Cliente empresarial, a diferencia de su lista,
            // no exige Gestión. El alta guiada sí comparte los roles de la lista.
            if (ruta.Equals("clientes/alta-guiada", StringComparison.OrdinalIgnoreCase)) ruta = "clientes";
            if (!Reglas.TryGetValue(ruta, out var regla))
            {
                // La ficha del Centro de la validación de contratistas se ofrece a quien el menú le ofrece su lista, que
                // exige los mismos roles y la línea vigente.
                if (ruta.StartsWith(RutaCentrosDeValidacion + "/", StringComparison.OrdinalIgnoreCase))
                    return Guid.TryParse(ruta.AsSpan(RutaCentrosDeValidacion.Length + 1), out _)
                        && subopciones.Contains("inbound-config-centros");

                var barra = ruta.IndexOf('/');
                return barra > 0 && Guid.TryParse(ruta.AsSpan(barra + 1), out _)
                    && ListasConFicha.Contains(ruta[..barra])
                    && RutaTrasCambioDeTenant.PaginaDe(ruta) is not null;
            }

            // Con encargo no pleno la página se niega aunque el rol efectivo la admita.
            if (rigenExclusiones && RutasExcluidasDelEncargo.Contains(ruta))
                return false;

            if (esCliente && RutasDelMenuDeCliente.Contains(ruta))
                return true;
            if (regla.EnlaceId is not null && enlaces.Contains(regla.EnlaceId))
                return true;
            if (regla.SubopcionId is not null)
                return subopciones.Contains(regla.SubopcionId);
            if (regla.Roles is not null)
                return contexto.TieneAlgunRol(regla.Roles);
            return regla.SoloAutenticado && autenticado;
        };
    }

    /// <summary>
    /// El contexto del menú para quien está en la sesión <paramref name="estado"/>, o null si no hay estado
    /// de autenticación. Resuelve lo opcional (lente de demo, Comunicaciones, mediador, línea Inbound) del contenedor, y un
    /// fallo al consultarlo nunca rompe la paleta ni un atajo: la consulta de plataforma y la de la línea Inbound
    /// (<see cref="ILineaInboundVigente"/>) fallan a «no».
    /// </summary>
    /// <param name="consultarPlataforma">Solo la paleta ofrece destinos de plataforma (Delegaciones); los atajos no necesitan la consulta.</param>
    public static async Task<ContextoMenuLateral?> ContextoAsync(
        Task<AuthenticationState>? estado, IServiceProvider servicios, bool consultarPlataforma, CancellationToken ct = default)
    {
        if (estado is null)
            return null;

        ct.ThrowIfCancellationRequested();
        var usuario = (await estado.WaitAsync(ct)).User;
        var papel = PapelActivo.SinPapel;
        try
        {
            if (usuario.Identity?.IsAuthenticated == true && servicios.GetService<ICurrentUserService>() is { } usuarioActual)
                papel = await usuarioActual.ObtenerPapelActivoConCancelacionAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
        {
            // Solo presentación. Sin papel confirmado conservamos los destinos del rol.
            // Las páginas vuelven a comprobar el papel y nunca reciben este valor de reserva.
        }

        var soloInboundEnOrigen = false;
        if (consultarPlataforma && papel == PapelActivo.TenantDeOrigen && servicios.GetService<ICriterioDeOutbound>() is { } criterio)
        {
            try
            {
                soloInboundEnOrigen = await criterio.CierraPorSoloInboundAsync(papel, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
            {
                soloInboundEnOrigen = true;
            }
        }

        VistaDemo? vista = null;
        try
        {
            if (servicios.GetService<IVistaDemoActual>() is { } vistaActual)
                vista = (await vistaActual.ObtenerEfectivaAsync(ct))?.Vista;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
        {
            // La lente solo puede ocultar: sin ella se ofrece lo que el rol real permite.
        }

        var esAdministradorPlataforma = false;
        if (consultarPlataforma && usuario.Identity?.IsAuthenticated == true && servicios.GetService<IMediator>() is { } mediador)
        {
            try
            {
                esAdministradorPlataforma = await mediador.Send(new EsAdministradorPlataformaQuery(), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
            {
                // Falla cerrado: sin la consulta no se ofrece un destino que solo es de plataforma.
            }
        }

        var comunicacionesActivo = servicios.GetService<IOptions<ComunicacionesOptions>>()?.Value.Activo ?? false;

        // Gate de los destinos de Inbound, el mismo que el de la sección del menú lateral (NavMenu): la línea Inbound del
        // Producto Contratado del Tenant beneficiario. Falla cerrado: sin sesión, sin el servicio registrado o si falla, no.
        var lineaInboundVigente = false;
        var configuracionRetirada = false;
        if (usuario.Identity?.IsAuthenticated == true && servicios.GetService<ILineaInboundVigente>() is { } lineaInbound)
        {
            try
            {
                lineaInboundVigente = await lineaInbound.EstaVigenteAsync(ct);
                configuracionRetirada = lineaInboundVigente && await lineaInbound.ConfiguracionRetiradaAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
            {
                lineaInboundVigente = false;
            }
        }

        // «Mis Clientes» sigue el menú lateral: el Tenant TEC ve algún contrato o puede gestionar la lectura
        // de sus documentos. Sin sesión, sin el servicio registrado o si falla, se deniega el destino.
        var esTenantTecInbound = false;
        if (usuario.Identity?.IsAuthenticated == true && servicios.GetService<IEsTenantTecInbound>() is { } tenantTec)
        {
            try
            {
                esTenantTecInbound = await tenantTec.EsAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
            {
                esTenantTecInbound = false;
            }
        }

        ct.ThrowIfCancellationRequested();
        return new ContextoMenuLateral(
            usuario, vista, comunicacionesActivo, esAdministradorPlataforma,
            default(PerfilVocabularioTenant), VariosTenants: false,
            MiTrabajoOculto: MiTrabajoVisibilidad.EstaOculto(servicios),
            LineaInboundVigente: lineaInboundVigente,
            ConfiguracionRetirada: configuracionRetirada,
            EsTenantTecInbound: esTenantTecInbound,
            ConPapelInbound: papel == PapelActivo.Inbound,
            OperacionQueYaNoAutoriza: papel == PapelActivo.OperacionQueYaNoAutoriza,
            SoloInboundEnOrigen: soloInboundEnOrigen);
    }
}
