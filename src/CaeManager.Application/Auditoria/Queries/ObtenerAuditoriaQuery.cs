using CaeManager.Application.Auditoria;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.Empresas;
using CaeManager.Application.Gestiones;
using CaeManager.Application.Proyectos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Trabajadores;
using CaeManager.Application.Vehiculos;
using CaeManager.Domain.Auditoria;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Auditoria.Queries;

/// <summary>
/// Con Id, devuelve el historial de la ficha si es visible en el ámbito efectivo del usuario.
/// Una ficha fuera de ese ámbito responde como una inexistente, con total cero.
/// Sin Id, el listado y la exportación del registro del Tenant propietario exigen el rol efectivo Administrador.
/// Application no conoce Identity/ApplicationUser (vive en
/// Infrastructure); Web resuelve UsuarioId → email/nombre después, con
/// UserManager, igual que ya hace con el resto de pantallas de Identity.
///
/// <para>
/// <c>DesdeUtc</c> (inclusivo) y <c>HastaUtc</c> (exclusivo) acotan por <c>FechaUtc</c>, la
/// clave de partición de la tabla (M-21). Nulos no acotan: la consulta no impone un rango por
/// defecto, porque la pestaña Historial de una entidad y la exportación sin parámetros necesitan
/// ver todo el historial. Quien pinta un listado sobre toda la tabla elige su rango (la pantalla
/// de Auditoría pone los últimos 90 días y lo muestra).
/// </para>
/// </summary>
[AreaDelEncargo("Auditoria")]
public record ObtenerAuditoriaQuery(
    string? EntidadTipo,
    Guid? UsuarioId,
    int Pagina = 1,
    int TamanoPagina = 30,
    Guid? EntidadId = null,
    DateTime? DesdeUtc = null,
    DateTime? HastaUtc = null) : IRequest<ResultadoPaginado<RegistroAuditoriaListaDto>>;

/// <summary>
/// Proyección para el listado paginado — sin <c>DatosAntes</c>/<c>DatosDespues</c>
/// (hallazgo del Módulo 8/9, auditoría 2026-08-30): el listado mostraba el
/// snapshot JSON completo de la entidad en cada una de las filas cargadas
/// (hasta 30 en pantalla, o el lote entero de <c>PaginadorExportacion</c> en
/// la exportación), cuando lo único que la UI necesita de ese JSON son estos
/// dos booleanos (y, desde el hallazgo P1 de Codex sobre la 4ª ronda de esta
/// PR, <see cref="RolId"/>). El detalle completo —usado solo por
/// <c>/auditoria/{id}/archivo-anterior</c>, un registro a la vez— sigue
/// viviendo en <see cref="RegistroAuditoriaDto"/> vía
/// <c>ObtenerRegistroAuditoriaPorIdQuery</c>, sin tocar.
/// </summary>
/// <param name="RolId">
/// Solo para <c>EntidadTipo == "RolDeUsuario"</c> (null en el resto): el
/// <c>RoleId</c> de <see cref="Microsoft.AspNetCore.Identity.IdentityUserRole{TKey}"/>
/// que <c>AuditoriaInterceptor</c> ya serializaba dentro de
/// <c>DatosAntes</c>/<c>DatosDespues</c>, pero que este listado descartaba —
/// sin él, una fila "RolDeUsuario / Creado" decía A QUIÉN se le concedió un
/// rol pero no CUÁL, y no se podía distinguir una concesión de Administrador
/// de una de Consulta. Application sigue sin conocer Identity/RoleManager
/// (vive en Infrastructure): expone el Id crudo, Web lo resuelve a nombre.
/// </param>
/// <param name="ActorRealUsuarioId">
/// Quien estaba detrás del teclado (<c>RegistroAuditoria.ActorRealUsuarioId</c>). <see cref="UsuarioId"/> es el autor
/// efectivo, el Usuario simulado durante una impersonación; sin este Id la pantalla no puede separarlos y atribuiría la
/// acción solo al simulado (contrato de lenguaje). Nulo en las filas anteriores a esa columna y en los guardados sin
/// identidad resuelta.
/// </param>
/// <param name="PorClienteEmpresarial">
/// El cambio lo hizo un Tenant TCE sobre datos de este Tenant TEC (<c>app_inbound_tce_alta_trabajador</c> y
/// <c>app_inbound_tce_corregir_trabajador</c>). La fila no guarda la persona (P-4), así que <see cref="UsuarioId"/> es nulo
/// sin que lo hiciera el sistema: quien la muestra dice «Cliente empresarial» y no «Sistema».
/// </param>
public record RegistroAuditoriaListaDto(
    Guid Id,
    string EntidadTipo,
    Guid EntidadId,
    string Accion,
    Guid? UsuarioId,
    DateTime FechaUtc,
    bool PuedeRestaurar,
    bool TieneArchivoAnterior,
    Guid? RolId = null,
    Guid? ActorRealUsuarioId = null,
    bool PorClienteEmpresarial = false)
{
    /// <summary>
    /// Hubo un Usuario simulado: el autor efectivo (<see cref="UsuarioId"/>) y quien estaba detrás del teclado son personas
    /// distintas. El interceptor escribe <c>UsuarioId = UsuarioSimulado ?? ActorReal</c>, así que un autor nulo no deja un
    /// Actor real aparte, y una fila anterior a la columna (Actor real nulo) no tiene nada que separar. Una sola definición
    /// para la pantalla y la exportación a Excel.
    /// </summary>
    public bool HayUsuarioSimulado => ActorRealUsuarioId is { } real && UsuarioId is { } efectivo && real != efectivo;
}

/// <summary>
/// Detalle completo de una fila de auditoría, con el snapshot JSON —usado
/// por <c>ObtenerRegistroAuditoriaPorIdQuery</c> para servir un único
/// registro a la vez (p. ej. <c>/auditoria/{id}/archivo-anterior</c>), nunca
/// para el listado paginado (ver <see cref="RegistroAuditoriaListaDto"/>).
/// </summary>
public record RegistroAuditoriaDto(
    Guid Id,
    string EntidadTipo,
    Guid EntidadId,
    string Accion,
    Guid? UsuarioId,
    DateTime FechaUtc,
    string? DatosAntes,
    string? DatosDespues);

public class ObtenerAuditoriaQueryHandler(
    IAuditoriaQueryContext dbContext,
    IEmpresasQueryContext empresasContext,
    ICentrosQueryContext centrosContext,
    ITrabajadoresQueryContext trabajadoresContext,
    IDocumentosQueryContext documentosContext,
    IVehiculosQueryContext vehiculosContext,
    IProyectosQueryContext proyectosContext,
    IGestionesQueryContext gestionesContext,
    ITenantActual tenantActual,
    ICurrentUserService currentUserService,
    IInvalidadorAlcance invalidadorAlcance,
    IEnumerable<IVisibilidadFichaDeAuditoria> fichas)
    : IRequestHandler<ObtenerAuditoriaQuery, ResultadoPaginado<RegistroAuditoriaListaDto>>
{
    private const string RolAdministrador = "Administrador";

    // Solo estas 8 tienen Restaurar*Command (patrón "Deshacer", ver
    // Project-Hydra-Negocio/tecnico/docs/archive/design/UX_PATTERNS.md § Eliminar) — son las únicas para las que la Auditoría
    // puede ofrecer una restauración real (H1, Project-Hydra-Negocio/tecnico/docs/ux-audit/14-administracion.md).
    private static readonly HashSet<string> EntidadesRestaurables =
        ["Cliente", "Empresa", "Centro", "Trabajador", "Documento", "Vehiculo", "Proyecto", "Gestion"];

    // Las cuatro acciones que la base registra en el Tenant TEC, sin usuario, cuando escribe un Tenant TCE. La acción sola no
    // basta: hace falta además que la fila nombre al Tenant TCE.
    private static readonly string[] AccionesDelClienteEmpresarial =
    [
        RegistroAuditoria.AccionAltaPorCliente, RegistroAuditoria.AccionCorreccionPorCliente,
        RegistroAuditoria.AccionTrabajadorNoGuardado, RegistroAuditoria.AccionAsignacionConfirmada,
    ];

    // AuditoriaInterceptor.SerializarValores escribe "RoleId" tal cual (nombre
    // de propiedad del CLR de IdentityUserRole<Guid>) — ver su comentario
    // sobre por qué EntidadId usa UserId y no RoleId. Marcador de texto, no
    // parseo de JSON, por el mismo motivo que EsCandidataARestaurar de abajo:
    // extraer 36 caracteres server-side es justo lo que Módulo 8/9 permite,
    // traer la columna entera para 30 filas es justo lo que evita.
    private const string MarcadorRoleId = "\"RoleId\":\"";

    public async Task<ResultadoPaginado<RegistroAuditoriaListaDto>> Handle(ObtenerAuditoriaQuery request, CancellationToken cancellationToken)
    {
        var autorizada = request.EntidadId is { } entidadId
            ? await EsFichaVisibleAsync(request.EntidadTipo, entidadId, cancellationToken)
            : await currentUserService.ObtenerRolEfectivoAsync() == RolAdministrador;
        if (!autorizada)
            return new([], 0, request.Pagina, request.TamanoPagina);

        var consulta = dbContext.RegistrosAuditoria.AsQueryable();

        if (!string.IsNullOrWhiteSpace(request.EntidadTipo))
            consulta = consulta.Where(r => r.EntidadTipo == request.EntidadTipo);

        if (request.UsuarioId is not null)
            consulta = consulta.Where(r => r.UsuarioId == request.UsuarioId);

        if (request.EntidadId is not null)
            consulta = consulta.Where(r => r.EntidadId == request.EntidadId);

        if (request.DesdeUtc is not null)
            consulta = consulta.Where(r => r.FechaUtc >= request.DesdeUtc);

        if (request.HastaUtc is not null)
            consulta = consulta.Where(r => r.FechaUtc < request.HastaUtc);

        var total = await consulta.CountAsync(cancellationToken);

        // Antes se traía DatosAntes/DatosDespues —el snapshot JSON completo—
        // de cada fila de la página (o del lote de exportación) solo para
        // calcular los dos booleanos de abajo y descartar el resto (hallazgo
        // Módulo 8/9). Los dos se traducen aquí a un substring determinista
        // sobre el TEXT ya almacenado, sin traer la columna entera: ambas
        // claves ("EstaEliminado", "ArchivoUrl") son nombres de propiedad del
        // CLR y AuditoriaInterceptor.SerializarValores serializa con
        // System.Text.Json por defecto — compacto, sin indentar, sin
        // reescribir mayúsculas — así que el marcador es exacto y no un
        // parseo aproximado. AuditoriaProyeccionSqlTests compara este
        // resultado contra JsonDocument.Parse para que las dos definiciones
        // no diverjan en silencio si el interceptor cambia de formato.
        //
        // StartsWith("{") es la única validación de forma que se puede pedir
        // a SQL sin traer la columna completa (hallazgo de Codex: el JSON
        // histórico anterior trataba cualquier texto no parseable como "no
        // candidato", y un substring puro no distingue eso de un TEXT
        // corrupto que por casualidad contenga el marcador). Sigue habiendo
        // un hueco residual frente a JsonDocument.Parse — un TEXT corrupto
        // que empiece por "{" y además contenga el marcador seguiría dando
        // un falso positivo — aceptado a propósito porque cerrarlo del todo
        // exige traer la columna entera, que es exactamente lo que este
        // cambio evita, y porque esta columna solo la escribe
        // AuditoriaInterceptor (JSON válido siempre): el caso solo se da ante
        // corrupción manual de la base, no ante datos que la aplicación
        // pueda producir.
        var candidatosPagina = await consulta
            .OrderByDescending(r => r.FechaUtc)
            .Skip((request.Pagina - 1) * request.TamanoPagina)
            .Take(request.TamanoPagina)
            .Select(r => new
            {
                r.Id,
                r.EntidadTipo,
                r.EntidadId,
                r.Accion,
                r.UsuarioId,
                r.ActorRealUsuarioId,
                r.FechaUtc,
                EsCandidataARestaurar =
                    EntidadesRestaurables.Contains(r.EntidadTipo) && r.Accion == "Modificado"
                    && r.DatosDespues != null && r.DatosDespues.StartsWith("{")
                    && r.DatosDespues.Contains("\"EstaEliminado\":true"),
                TieneArchivoAnteriorCandidato =
                    r.EntidadTipo == "Documento" && r.Accion == "Modificado"
                    && r.DatosAntes != null && r.DatosAntes.StartsWith("{")
                    && r.DatosAntes.Contains("\"ArchivoUrl\":\""),
                // Solo para "RolDeUsuario": Creado trae el JSON en
                // DatosDespues, Eliminado (revocar) en DatosAntes — nunca los
                // dos ni ninguno (IdentityUserRole<Guid> solo se da de alta o
                // de baja, jamás Modified: su clave es UserId+RoleId sin
                // campos editables). Para cualquier OTRO EntidadTipo esto es
                // null, así que el resto de filas nunca paga el coste de leer
                // su columna JSON, que es justo lo que evita el resto de este
                // método.
                JsonRolDeUsuario = r.EntidadTipo == "RolDeUsuario" ? (r.DatosDespues ?? r.DatosAntes) : null,
                PorClienteEmpresarial =
                    r.UsuarioId == null && AccionesDelClienteEmpresarial.Contains(r.Accion)
                    && r.DatosDespues != null && r.DatosDespues.Contains("\"TenantTceId\":")
            })
            .ToListAsync(cancellationToken);

        // El JSON histórico de DatosDespues solo dice que ESE cambio puso
        // EstaEliminado=true — no que la entidad siga eliminada HOY. Si se
        // restauró después, esta fila de auditoría sigue siendo el registro
        // de aquel borrado (es historia), pero el botón "Restaurar" de la
        // pantalla ya no tiene nada que hacer: el Restaurar*Command lo
        // rechazaría porque la entidad ya no está eliminada. Por eso el
        // candidato histórico se cruza aquí con el estado actual, con una
        // única consulta por lote y por tabla (evita N+1 en TamanoPagina
        // filas) y siempre acotada a TenantId — la misma frontera de
        // aislamiento que exige cualquier IgnoreQueryFilters() nuevo.
        var candidatos = candidatosPagina
            .Where(r => r.EsCandidataARestaurar)
            .Select(r => (r.EntidadTipo, r.EntidadId))
            .ToList();

        var siguenEliminadasHoy = await ObtenerEliminadasActualmenteAsync(candidatos, cancellationToken);

        var elementos = candidatosPagina
            .Select(r => new RegistroAuditoriaListaDto(
                r.Id, r.EntidadTipo, r.EntidadId, r.Accion, r.UsuarioId, r.FechaUtc,
                r.EsCandidataARestaurar
                    && siguenEliminadasHoy.TryGetValue(r.EntidadTipo, out var idsEliminados)
                    && idsEliminados.Contains(r.EntidadId),
                r.TieneArchivoAnteriorCandidato,
                ExtraerRolId(r.JsonRolDeUsuario),
                r.ActorRealUsuarioId,
                r.PorClienteEmpresarial))
            .ToList();

        return new ResultadoPaginado<RegistroAuditoriaListaDto>(elementos, total, request.Pagina, request.TamanoPagina);
    }

    private async Task<bool> EsFichaVisibleAsync(string? entidadTipo, Guid entidadId, CancellationToken cancellationToken)
    {
        var ficha = fichas.SingleOrDefault(f => f.EntidadTipo == entidadTipo);
        if (ficha is null) return false;

        // La ficha puede seguir abierta después de que otro circuito revoque la Asignación de Cartera.
        invalidadorAlcance.Invalidar();
        return await ficha.EsVisibleAsync(entidadId, cancellationToken);
    }

    /// <summary>
    /// Estado ACTUAL de cada candidato (agrupado por tabla, un lote por
    /// tipo — nunca una consulta por fila). "Cliente" y "Empresa" son el
    /// mismo tipo persistido desde F3b (ver RestaurarClienteCommand): ambos
    /// EntidadTipo se resuelven contra Empresas.
    ///
    /// Un tipo que esté en <c>EntidadesRestaurables</c> y no tenga aquí su cruce nunca ofrece el
    /// botón: <c>PuedeRestaurar</c> exige encontrarlo en este diccionario. Añadir un tipo son las
    /// dos cosas (Listados 5/7: Vehículo, Proyecto y Gestión).
    ///
    /// <c>IgnoreQueryFilters()</c> hace falta porque el filtro global de
    /// soft-delete excluiría justo las filas que se buscan (las eliminadas);
    /// como ese filtro combina tenant + soft-delete en una sola condición,
    /// ignorarlo también deja de filtrar por tenant — por eso TenantId se
    /// compara aquí a mano, igual que en cada Restaurar*Command. Sin esa
    /// comprobación, una entidad de OTRO tenant con el mismo Id contaría
    /// como "sigue eliminada" y el botón de restaurar en el registro de
    /// auditoría de un tenant ofrecería recuperar la fila de otro.
    /// </summary>
    private async Task<Dictionary<string, HashSet<Guid>>> ObtenerEliminadasActualmenteAsync(
        List<(string EntidadTipo, Guid EntidadId)> candidatos, CancellationToken cancellationToken)
    {
        var resultado = new Dictionary<string, HashSet<Guid>>();
        var tenantId = tenantActual.TenantId;

        var idsEmpresa = candidatos
            .Where(c => c.EntidadTipo is "Cliente" or "Empresa")
            .Select(c => c.EntidadId)
            .Distinct()
            .ToArray();
        if (idsEmpresa.Length > 0)
        {
            var eliminadas = (await empresasContext.Empresas
                .IgnoreQueryFilters()
                .Where(e => e.TenantId == tenantId && idsEmpresa.Contains(e.Id) && e.EstaEliminado)
                .Select(e => e.Id)
                .ToListAsync(cancellationToken))
                .ToHashSet();
            resultado["Cliente"] = eliminadas;
            resultado["Empresa"] = eliminadas;
        }

        var idsCentro = candidatos.Where(c => c.EntidadTipo == "Centro").Select(c => c.EntidadId).Distinct().ToArray();
        if (idsCentro.Length > 0)
        {
            resultado["Centro"] = (await centrosContext.Centros
                .IgnoreQueryFilters()
                .Where(c => c.TenantId == tenantId && idsCentro.Contains(c.Id) && c.EstaEliminado)
                .Select(c => c.Id)
                .ToListAsync(cancellationToken))
                .ToHashSet();
        }

        var idsTrabajador = candidatos.Where(c => c.EntidadTipo == "Trabajador").Select(c => c.EntidadId).Distinct().ToArray();
        if (idsTrabajador.Length > 0)
        {
            resultado["Trabajador"] = (await trabajadoresContext.Trabajadores
                .IgnoreQueryFilters()
                .Where(t => t.TenantId == tenantId && idsTrabajador.Contains(t.Id) && t.EstaEliminado)
                .Select(t => t.Id)
                .ToListAsync(cancellationToken))
                .ToHashSet();
        }

        var idsDocumento = candidatos.Where(c => c.EntidadTipo == "Documento").Select(c => c.EntidadId).Distinct().ToArray();
        if (idsDocumento.Length > 0)
        {
            resultado["Documento"] = (await documentosContext.Documentos
                .IgnoreQueryFilters()
                .Where(d => d.TenantId == tenantId && idsDocumento.Contains(d.Id) && d.EstaEliminado)
                .Select(d => d.Id)
                .ToListAsync(cancellationToken))
                .ToHashSet();
        }

        var idsVehiculo = candidatos.Where(c => c.EntidadTipo == "Vehiculo").Select(c => c.EntidadId).Distinct().ToArray();
        if (idsVehiculo.Length > 0)
        {
            resultado["Vehiculo"] = (await vehiculosContext.Vehiculos
                .IgnoreQueryFilters()
                .Where(x => x.TenantId == tenantId && idsVehiculo.Contains(x.Id) && x.EstaEliminado)
                .Select(x => x.Id)
                .ToListAsync(cancellationToken))
                .ToHashSet();
        }

        var idsProyecto = candidatos.Where(c => c.EntidadTipo == "Proyecto").Select(c => c.EntidadId).Distinct().ToArray();
        if (idsProyecto.Length > 0)
        {
            resultado["Proyecto"] = (await proyectosContext.Proyectos
                .IgnoreQueryFilters()
                .Where(x => x.TenantId == tenantId && idsProyecto.Contains(x.Id) && x.EstaEliminado)
                .Select(x => x.Id)
                .ToListAsync(cancellationToken))
                .ToHashSet();
        }

        var idsGestion = candidatos.Where(c => c.EntidadTipo == "Gestion").Select(c => c.EntidadId).Distinct().ToArray();
        if (idsGestion.Length > 0)
        {
            resultado["Gestion"] = (await gestionesContext.Gestiones
                .IgnoreQueryFilters()
                .Where(x => x.TenantId == tenantId && idsGestion.Contains(x.Id) && x.EstaEliminado)
                .Select(x => x.Id)
                .ToListAsync(cancellationToken))
                .ToHashSet();
        }

        return resultado;
    }

    /// <summary>
    /// Extracción en memoria (tras <c>ToListAsync</c>), no traducida a SQL: el
    /// texto ya llegó (solo para filas "RolDeUsuario", ver
    /// <c>JsonRolDeUsuario</c> arriba) y aquí basta <c>string.IndexOf</c>/
    /// <c>Substring</c> corrientes. El formato de <c>Guid</c> por defecto de
    /// <c>System.Text.Json</c> es siempre el hyphenated de 36 caracteres —
    /// mismo supuesto que <c>AuditoriaProyeccionSqlTests</c> ya verifica para
    /// el resto de marcadores de este fichero.
    /// </summary>
    private static Guid? ExtraerRolId(string? json)
    {
        if (json is null) return null;
        var inicio = json.IndexOf(MarcadorRoleId, StringComparison.Ordinal);
        if (inicio < 0) return null;
        inicio += MarcadorRoleId.Length;
        return inicio + 36 <= json.Length && Guid.TryParse(json.Substring(inicio, 36), out var rolId) ? rolId : null;
    }
}
