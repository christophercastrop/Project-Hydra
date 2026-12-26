using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.Documentos.SituacionEnCentro;
using CaeManager.Application.Empresas;
using CaeManager.Application.Integraciones;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Documentos;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Documentos.Queries.ObtenerAcreditacionesPorProveedor;

/// <summary>
/// Cierra el hallazgo P-04 de la auditoría de producto 2026-08-16 en su
/// forma completa: <see cref="Dashboard.Queries.ObtenerPendientePorPlataformaQuery"/>
/// ya dice "Nalanda: 14 pendientes de subir · 3 rechazados" en Inicio, pero
/// no hay ningún sitio donde ver CUÁLES son esos 14 documentos ni marcarlos
/// — esta query es el drill-down real: Proveedor → Cliente (del Centro del
/// canal) → Documento, con el último motivo de rechazo si lo hay. Mismo
/// alcance por Centro que ObtenerPendientePorPlataformaQuery (la unidad real
/// de "dónde hay que subir esto" es el CanalGestionDocumental).
///
/// <para>
/// Además del Centro, el Documento: una acreditación solo sale si quien mira alcanza el Documento que se acredita, con la
/// misma regla que marcarla como subida y las demás escrituras sobre ella
/// (<see cref="DocumentoAlcanceExtensions.DocumentoVisibleAsync"/>): el Trabajador visible o la Empresa en alcance de
/// gestión. Llevar el Centro no basta para ver al Trabajador de otra Asignación de Cartera. Se decide dentro de la
/// consulta, por conjunto. Solo se acreditan Documentos de Trabajador y de Empresa (<c>AltaAcreditacionesPlataformaService</c>);
/// uno de otro ámbito no sale salvo que esta regla se amplíe. Que una fila falte no significa que la acreditación no exista:
/// nadie puede darla de baja por no verla aquí.
/// </para>
///
/// Segundo consumidor (Incremento 2 del MVP1 de extensión de navegador, ver
/// Project-Hydra-Negocio/tecnico/ARQUITECTURA-INTEGRACIONES.md § 14 en el repositorio de negocio):
/// <c>AcreditacionesPendientesEndpoints</c> reutiliza esta misma query sin
/// duplicar el filtro de cartera, pero proyecta un DTO propio con solo los campos que lee la extensión: no recibe
/// el canal de gestión documental, la URL de acceso, la vigencia ni el motivo de rechazo.
///
/// <see cref="ProveedorAcreditacionesDto.ProveedorActivo"/> (MVP2, § 14.5): el
/// *kill switch* remoto de la extensión. Deliberadamente NO se filtran aquí
/// los proveedores inactivos — la cartera pendiente sigue existiendo en Hydra
/// aunque el conector de la extensión esté apagado; es la extensión quien
/// decide, con este dato, si ofrece o no el botón "Subir" (ver
/// <c>extension/popup.js</c>). Bloquear la injección en sí no puede vivir en
/// esta query: ocurre enteramente en el navegador del gestor, fuera del
/// alcance de cualquier respuesta HTTP.
/// </summary>
/// <param name="IncluirAceptadas">
/// Por defecto la consulta devuelve solo lo que hay que trabajar —lo que
/// falta subir y lo que la plataforma rechazó—, que es lo que necesitan la
/// Bandeja y la extensión de navegador. El drill-down por
/// plataforma pide además las aceptadas, porque es la única pantalla desde la
/// que se puede anotar hasta cuándo vale un documento allí.
///
/// <para>
/// Se incluyen TODAS las aceptadas, no solo las que tienen la vigencia sin
/// confirmar o vencida. Acotarlo a esas dos dejaba fuera precisamente el caso
/// que hay que poder arreglar: una fecha futura mal tecleada, que no se podría
/// corregir hasta que venciera. La única salida habría sido rechazar y volver a
/// aceptar, escribiendo un rechazo que nunca ocurrió en un historial que es
/// inmutable a propósito.
/// </para>
/// </param>
/// <param name="IncluirSubidas">
/// Las acreditaciones <c>Subida</c> —ya enviadas, esperando la respuesta de la
/// plataforma— no son trabajo pendiente, así que la Bandeja y la extensión no
/// las piden. El drill-down por plataforma sí, porque es donde el Gestor CAE
/// registra esa respuesta (Aceptada o Rechazada): sin ellas, marcar «subido»
/// hacía desaparecer la fila y dejaba el estado sin salida.
/// </param>
/// <param name="IncluirVencidasEnPlataforma">
/// Solo las aceptadas cuya vigencia <b>en la plataforma</b> ya venció
/// (<see cref="EstadoVigenciaEnPlataforma.VenceEnFecha"/> con la fecha pasada):
/// la plataforma dejó de darlas por buenas y hay que renovarlas allí. Las pide
/// Mi trabajo agregada, que las presenta como bloqueo (decisión P12,
/// 2026-09-23). No trae el resto de aceptadas, que <paramref name="IncluirAceptadas"/>
/// sí trae: la cola solo quiere las que ya no valen.
/// </param>
/// <param name="SoloSubiblesExtension">Excluye los rechazos vigentes para la extensión; renovar deja una acreditación pendiente.</param>
/// <param name="SoloDocumentosDeEmpresaId">
/// Solo los documentos de ESTA Empresa (los suyos, de Ámbito Empresa, no los de sus Trabajadores): la pestaña
/// «Plataformas» de Empresa 360. Es el mismo alcance de gestión de siempre, más la comprobación de que la Empresa es visible;
/// una Empresa fuera de alcance devuelve la lista vacía, igual que el resto de consultas de Empresa 360.
/// </param>
/// <param name="IncluirDominios">
/// Rellena <see cref="ProveedorAcreditacionesDto.Dominios"/>. Solo lo pide la extensión, que filtra por el
/// portal abierto; el resto de consumidores (Bandeja, Mi trabajo, drill-down) no los usan y así no pagan una
/// consulta más a la base (el presupuesto de consultas de Mi trabajo está medido al límite).
/// </param>
[AreaDelEncargo("Documentos")]
public record ObtenerAcreditacionesPorProveedorQuery(
    bool IncluirAceptadas = false, bool IncluirSubidas = false, bool IncluirVencidasEnPlataforma = false,
    Guid? SoloDocumentosDeEmpresaId = null, bool SoloSubiblesExtension = false, bool IncluirDominios = false)
    : IRequest<IReadOnlyList<ProveedorAcreditacionesDto>>;

/// <param name="Dominios">
/// Los dominios del portal del Proveedor (<c>DominioProveedorPlataformaCae</c>,
/// sin protocolo ni ruta; cada uno vale también para sus subdominios). La
/// extensión los compara con el host de la pestaña para ofrecer en un portal solo
/// los documentos de SU Plataforma CAE: sin esto, un documento acreditado en
/// una plataforma podía ponerse en el formulario de otra. Vacía si el catálogo
/// no registra ningún dominio del Proveedor: entonces la extensión no ofrece
/// nada de él en ningún portal (ante la duda, no se divulga). También vacía, o
/// <c>null</c>, cuando la consulta no pide <c>IncluirDominios</c>.
/// </param>
/// <param name="ProveedoresSolapados">Los demás Proveedores con dominios que se solapan con los de este (ver <see cref="ProveedorSolapadoDto"/>).</param>
public record ProveedorAcreditacionesDto(
    Guid ProveedorPlataformaCaeId, string ProveedorNombre, string ProveedorCodigo,
    IReadOnlyList<ClienteAcreditacionesDto> Clientes, bool ProveedorActivo = true,
    IReadOnlyList<string>? Dominios = null,
    IReadOnlyList<ProveedorSolapadoDto>? ProveedoresSolapados = null);

/// <summary>
/// Otro Proveedor del catálogo con un dominio igual o solapado (uno subdominio del otro) a alguno de los del Proveedor
/// que lo lista: Sabentis y Quirón Prevención comparten «quironprevencion.com» a propósito, y Twind posee «ctaima.com».
/// La extensión lo necesita aunque ese Proveedor no tenga documentos pendientes: en un portal que casa con los dos,
/// gana el dominio más largo y, si empatan, pregunta a la persona cuál es en vez de elegir a ciegas.
/// </summary>
public record ProveedorSolapadoDto(Guid ProveedorPlataformaCaeId, string Nombre, IReadOnlyList<string> Dominios);

public record ClienteAcreditacionesDto(Guid ClienteId, string ClienteNombre, IReadOnlyList<AcreditacionDrillDownDto> Documentos);

/// <param name="VencidaEnPlataforma">
/// True si la vigencia anotada en la plataforma
/// (<see cref="EstadoVigenciaEnPlataforma.VenceEnFecha"/>) ya pasó: vale hasta
/// esa fecha inclusive. Se calcula en la misma consulta y con la misma fecha
/// de hoy que usa <c>IncluirVencidasEnPlataforma</c> para elegir las filas, así
/// que quien lo lea no necesita volver a comparar fechas ni leer el reloj por
/// su cuenta (entre las dos lecturas podía cambiar el día).
/// </param>
/// <param name="UrlAccesoCanal">
/// La dirección del portal tal como la anotó el Gestor CAE en el canal del
/// Centro (<c>CanalGestionDocumental.UrlAcceso</c>), para «Abrir portal» desde
/// la fila (P0-9b). <c>null</c> si la guardada puede llevar credenciales
/// (<c>CredencialesEnUrl</c>): la credencial no viaja por esta consulta.
/// </param>
/// <param name="UltimoMotivoRechazo">
/// El último motivo del historial de rechazos de la acreditación, sea cual sea su estado actual, solo para los roles de
/// <c>SituacionDocumentosEnCentrosService.RolesQueLeenReclamaciones</c>: <c>null</c> para Consulta (decisión de Chris del
/// 2026-11-15). El rol Cliente no recibe filas (su lista de Centros de gestión es vacía).
/// </param>
/// <param name="UrlAccesoOculta">Hay una dirección guardada que no se devuelve porque puede llevar credenciales: la pantalla lo dice.</param>
/// <param name="RechazadaEnUtc">
/// Cuándo se anotó en TALVEG el rechazo vigente: la <c>FechaUtc</c> del mismo registro del historial del que sale
/// <see cref="UltimoMotivoRechazo"/>, con el mismo corte por rol. No es la fecha que dio la plataforma. <c>null</c> si la
/// acreditación no está Rechazada, si no hay registro o si quien mira no lee el motivo.
/// </param>
/// <param name="CanalNombre">La etiqueta de propósito del canal: distingue dos accesos del mismo Centro.</param>
public record AcreditacionDrillDownDto(
    Guid AcreditacionId, Guid DocumentoId, string PropietarioNombre, string TipoDocumentoNombre,
    EstadoAcreditacion Estado, string? UltimoMotivoRechazo,
    Guid? TrabajadorId = null, Guid? EmpresaId = null, Guid? CentroId = null, Guid? TipoDocumentoId = null,
    Guid? CanalGestionDocumentalId = null,
    EstadoVigenciaEnPlataforma EstadoVigencia = EstadoVigenciaEnPlataforma.SinConfirmar,
    DateOnly? FechaVencimientoEnPlataforma = null,
    bool VencidaEnPlataforma = false,
    string? UrlAccesoCanal = null,
    string? CentroNombre = null,
    bool UrlAccesoOculta = false,
    DateTime? RechazadaEnUtc = null,
    string? CanalNombre = null,
    Guid Version = default);

public class ObtenerAcreditacionesPorProveedorQueryHandler(
    IDocumentosQueryContext documentosContext, ICentrosQueryContext centrosContext,
    IProveedoresPlataformaCaeQueryContext proveedoresContext,
    ITrabajadoresQueryContext trabajadoresContext, IEmpresasQueryContext empresasContext,
    ITiposDocumentoQueryContext tiposDocumentoContext, IAlcanceDatosService alcanceDatos, ICurrentUserService currentUserService)
    : IRequestHandler<ObtenerAcreditacionesPorProveedorQuery, IReadOnlyList<ProveedorAcreditacionesDto>>
{
    public async Task<IReadOnlyList<ProveedorAcreditacionesDto>> Handle(
        ObtenerAcreditacionesPorProveedorQuery request, CancellationToken cancellationToken)
    {
        // Conserva el ámbito de gestión: esta consulta alimenta acciones de acreditación.
        if (request.SoloDocumentosDeEmpresaId is { } empresaDelFiltro
            && !await alcanceDatos.EmpresaVisibleAsync(empresaDelFiltro, cancellationToken))
            return [];

        var soloEmpresaId = request.SoloDocumentosDeEmpresaId;
        var centroIdsVisibles = await alcanceDatos.ObtenerCentroIdsParaGestionAsync(cancellationToken);
        // null = sin restricción, como en el resto de listas de alcance.
        var trabajadorIdsVisibles = await alcanceDatos.ObtenerTrabajadorIdsVisiblesAsync(cancellationToken);
        var empresaIdsParaGestion = await alcanceDatos.ObtenerEmpresaIdsParaGestionAsync(cancellationToken);
        var incluirAceptadas = request.IncluirAceptadas;
        var incluirSubidas = request.IncluirSubidas;
        var incluirVencidas = request.IncluirVencidasEnPlataforma;
        var hoy = DiaDeNegocio.Hoy();

        var canalesQuery = centrosContext.CanalesGestionDocumental
            .Where(c => c.Tipo == TipoCanalGestion.Plataforma);
        if (centroIdsVisibles is not null)
            canalesQuery = canalesQuery.Where(c => centroIdsVisibles.Contains(c.CentroId));

        var acreditaciones = documentosContext.AcreditacionesDocumentoPlataforma;
        if (request.SoloSubiblesExtension)
            acreditaciones = acreditaciones.Where(ReglaSubidaAcreditacion.SinRechazoVigente);

        var filas = await (
            from acreditacion in acreditaciones
            where acreditacion.Estado == EstadoAcreditacion.PendienteDeSubir
                  || acreditacion.Estado == EstadoAcreditacion.Rechazada
                  || (incluirAceptadas && acreditacion.Estado == EstadoAcreditacion.Aceptada)
                  || (incluirSubidas && acreditacion.Estado == EstadoAcreditacion.Subida)
                  || (incluirVencidas && acreditacion.Estado == EstadoAcreditacion.Aceptada
                      && acreditacion.EstadoVigencia == EstadoVigenciaEnPlataforma.VenceEnFecha
                      && acreditacion.FechaVencimientoEnPlataforma < hoy)
            join canal in canalesQuery on acreditacion.CanalGestionDocumentalId equals canal.Id
            join centro in centrosContext.Centros on canal.CentroId equals centro.Id
            // P1-X2: los canales que conserve un Centro sin gestión CAE no
            // generan trabajo de acreditación (ni pendientes ni rechazos).
            where centro.GestionCae != ModalidadGestionCae.SinGestionCae
            join documento in documentosContext.Documentos.Operativos() on acreditacion.DocumentoId equals documento.Id
            where soloEmpresaId == null || (documento.EmpresaId == soloEmpresaId && documento.TrabajadorId == null)
            where (documento.TrabajadorId != null
                   && (trabajadorIdsVisibles == null || trabajadorIdsVisibles.Contains(documento.TrabajadorId!.Value)))
                  || (documento.TrabajadorId == null && documento.EmpresaId != null
                      && (empresaIdsParaGestion == null || empresaIdsParaGestion.Contains(documento.EmpresaId!.Value)))
            join tipoDocumento in tiposDocumentoContext.TiposDocumento on documento.TipoDocumentoId equals tipoDocumento.Id
            select new
            {
                acreditacion.Id,
                acreditacion.DocumentoId,
                acreditacion.Estado,
                acreditacion.EstadoVigencia,
                acreditacion.FechaVencimientoEnPlataforma,
                acreditacion.Version,
                ProveedorId = canal.ProveedorPlataformaCaeId,
                CanalGestionDocumentalId = canal.Id,
                canal.UrlAcceso,
                canal.EtiquetaProposito,
                CentroId = centro.Id,
                CentroNombre = centro.Nombre,
                centro.ClienteId,
                documento.TrabajadorId,
                documento.EmpresaId,
                documento.TipoDocumentoId,
                TipoDocumentoNombre = tipoDocumento.Nombre
            })
            .ToListAsync(cancellationToken);

        if (filas.Count == 0) return [];

        var proveedorIds = filas.Where(f => f.ProveedorId is not null).Select(f => f.ProveedorId!.Value).Distinct().ToList();
        var proveedores = await proveedoresContext.ProveedoresPlataformaCae
            .Where(p => proveedorIds.Contains(p.Id))
            .ToDictionaryAsync(p => p.Id, p => (p.Nombre, p.Codigo, p.Activo), cancellationToken);

        // Los dominios de TODO el catálogo (es global y pequeño): hace falta saber también qué otros Proveedores
        // comparten o solapan los dominios de cada uno, para que la extensión no elija a ciegas entre dos.
        var dominiosDelCatalogo = request.IncluirDominios
            ? (await proveedoresContext.DominiosProveedorPlataformaCae
                    .Select(d => new { d.ProveedorPlataformaCaeId, d.Dominio })
                    .ToListAsync(cancellationToken))
                .GroupBy(d => d.ProveedorPlataformaCaeId)
                .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(d => d.Dominio).Distinct().OrderBy(d => d, StringComparer.Ordinal).ToList())
            : new Dictionary<Guid, IReadOnlyList<string>>();

        var solapadosPorProveedor = proveedorIds.ToDictionary(
            id => id, id => ResolucionProveedorPlataformaCaeService.ProveedoresSolapados(id, dominiosDelCatalogo));
        var nombresDeSolapados = new Dictionary<Guid, string>();
        var idsSolapados = solapadosPorProveedor.Values.SelectMany(v => v).Distinct().ToList();
        if (idsSolapados.Count > 0)
            nombresDeSolapados = await proveedoresContext.ProveedoresPlataformaCae
                .Where(p => idsSolapados.Contains(p.Id))
                .ToDictionaryAsync(p => p.Id, p => p.Nombre, cancellationToken);
        // Centro.ClienteId ya apunta a Empresas (F3): el "Cliente" dueño del Centro
        // se resuelve contra Empresas, no contra la tabla Clientes congelada.
        // Los Clientes y las Empresas propietarias son filas de la misma tabla: una sola ida para las dos (R-09). Cada
        // diccionario solo se consulta por su clave, así que compartirlo da el mismo nombre que dos lecturas separadas.
        var clienteIds = filas.Select(f => f.ClienteId).Distinct().ToList();
        var empresaIds = filas.Where(f => f.EmpresaId is not null).Select(f => f.EmpresaId!.Value).Distinct().ToList();
        var empresaIdsALeer = clienteIds.Concat(empresaIds).Distinct().ToList();
        var razonesSociales = await empresasContext.Empresas
            .Where(e => empresaIdsALeer.Contains(e.Id))
            .ToDictionaryAsync(e => e.Id, e => e.RazonSocial, cancellationToken);
        var clientes = razonesSociales;
        var empresas = razonesSociales;

        var trabajadorIds = filas.Where(f => f.TrabajadorId is not null).Select(f => f.TrabajadorId!.Value).Distinct().ToList();
        var trabajadores = trabajadorIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await trabajadoresContext.Trabajadores
                .Where(t => trabajadorIds.Contains(t.Id))
                .ToDictionaryAsync(t => t.Id, t => t.Nombre + " " + t.Apellidos, cancellationToken);

        // El motivo sale del historial de rechazos, donde también queda el de un rechazo anotado a mano: lo leen solo los roles
        // de la trazabilidad interna (decisión de Chris del 2026-11-15). Consulta recibe el resto de la fila, también la
        // dirección del portal; para él el historial ni se lee. El rol Cliente ya no llega aquí con filas (lista de gestión vacía).
        var acreditacionIds = filas.Select(f => f.Id).ToList();
        // Motivo y fecha salen de una sola fila por acreditación (la última): así no pueden venir de dos rechazos distintos.
        var ultimosRechazos = !await SituacionDocumentosEnCentrosService.RolLeeTrazabilidadInternaAsync(currentUserService)
            ? new Dictionary<Guid, (string Motivo, DateTime FechaUtc)>()
            : (await documentosContext.RechazosAcreditacionDocumentoPlataforma
                    .Where(r => acreditacionIds.Contains(r.AcreditacionId))
                    .GroupBy(r => r.AcreditacionId)
                    .Select(g => new
                    {
                        AcreditacionId = g.Key,
                        Ultimo = g.OrderByDescending(r => r.FechaUtc).ThenByDescending(r => r.Id)
                            .Select(r => new { r.MotivoLiteral, r.FechaUtc }).First()
                    })
                    .ToListAsync(cancellationToken))
                .ToDictionary(x => x.AcreditacionId, x => (Motivo: x.Ultimo.MotivoLiteral, x.Ultimo.FechaUtc));

        string PropietarioNombre(Guid? trabajadorId, Guid? empresaId) =>
            trabajadorId is { } tId && trabajadores.TryGetValue(tId, out var trabajador) ? trabajador
            : empresaId is { } eId && empresas.TryGetValue(eId, out var nombreEmpresa) ? nombreEmpresa
            : "—";

        return filas
            .Where(f => f.ProveedorId is not null)
            .GroupBy(f => f.ProveedorId!.Value)
            .Select(porProveedor =>
            {
                var (nombreProveedor, codigoProveedor, proveedorActivo) = proveedores.GetValueOrDefault(porProveedor.Key, ("Plataforma", "", true));
                var porCliente = porProveedor
                    .GroupBy(f => f.ClienteId)
                    .Select(g => new ClienteAcreditacionesDto(
                        g.Key,
                        clientes.GetValueOrDefault(g.Key, "—"),
                        g.Select(f => new AcreditacionDrillDownDto(
                                f.Id, f.DocumentoId, PropietarioNombre(f.TrabajadorId, f.EmpresaId), f.TipoDocumentoNombre,
                                f.Estado, ultimosRechazos.TryGetValue(f.Id, out var rechazo) ? rechazo.Motivo : null,
                                f.TrabajadorId, f.EmpresaId, f.CentroId, f.TipoDocumentoId,
                                f.CanalGestionDocumentalId,
                                f.EstadoVigencia, f.FechaVencimientoEnPlataforma,
                                VencidaEnPlataforma: f.EstadoVigencia == EstadoVigenciaEnPlataforma.VenceEnFecha
                                                     && f.FechaVencimientoEnPlataforma < hoy,
                                UrlAccesoCanal: CredencialesEnUrl.Visible(f.UrlAcceso), CentroNombre: f.CentroNombre,
                                UrlAccesoOculta: CredencialesEnUrl.Contiene(f.UrlAcceso),
                                RechazadaEnUtc: f.Estado == EstadoAcreditacion.Rechazada && ultimosRechazos.TryGetValue(f.Id, out var vigente)
                                    ? vigente.FechaUtc : null,
                                CanalNombre: f.EtiquetaProposito,
                                Version: f.Version))
                            .OrderBy(d => d.PropietarioNombre)
                            .ToList()))
                    .OrderBy(c => c.ClienteNombre)
                    .ToList();

                return new ProveedorAcreditacionesDto(porProveedor.Key, nombreProveedor, codigoProveedor, porCliente, proveedorActivo,
                    dominiosDelCatalogo.GetValueOrDefault(porProveedor.Key) ?? [],
                    solapadosPorProveedor.GetValueOrDefault(porProveedor.Key, [])
                        .Where(nombresDeSolapados.ContainsKey)
                        .Select(id => new ProveedorSolapadoDto(id, nombresDeSolapados[id], dominiosDelCatalogo[id]))
                        .OrderBy(s => s.Nombre, StringComparer.Ordinal)
                        .ToList());
            })
            .OrderByDescending(p => p.Clientes.Sum(c => c.Documentos.Count(d => d.Estado == EstadoAcreditacion.PendienteDeSubir)))
            .ToList();
    }
}
