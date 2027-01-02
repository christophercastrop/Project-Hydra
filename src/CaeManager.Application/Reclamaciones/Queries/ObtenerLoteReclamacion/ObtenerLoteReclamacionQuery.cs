using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Application.Asignaciones;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Contactos;
using CaeManager.Application.Documentos;
using CaeManager.Application.Empresas;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Documentos;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Reclamaciones.Queries.ObtenerLoteReclamacion;

/// <summary>
/// Agrupa por Cliente los Documentos de sus Trabajadores (vía Asignación
/// activa a un Centro de ese Cliente — mismo join que
/// ObtenerAlertasQueryHandler.ObtenerFaltantesAsync) que vencen dentro de los
/// próximos 3 meses o ya vencieron, para poder reclamarlos en un único correo
/// por Cliente en vez de uno por Documento. Cubre SOLO los Documentos de
/// Trabajador: los de ámbito Empresa tienen su propia hermana
/// (ObtenerLoteReclamacionEmpresaQuery), que aplica los plazos de los Centros de la Empresa.
/// Los de Cliente empresarial, Vehículo y Proyecto siguen sin camino de reclamación.
/// Un mismo Trabajador con Asignaciones activas en Centros de
/// varios Clientes (relación Empresa-Cliente N:N, ver Project-Hydra-Negocio/tecnico/DOMAIN.md) puede
/// aparecer reclamado desde más de un Cliente — es el comportamiento
/// correcto: cada titular necesita saberlo para su propio Centro.
///
/// <paramref name="CentroId"/> acota el lote a un único Centro — lo usa
/// Centro 360 para "reclamar documentación de este centro" sin mandar de
/// paso lo pendiente de otros centros del mismo Cliente. Un Centro pertenece
/// a un único Cliente, así que con el filtro puesto el resultado tiene como
/// mucho un elemento. Null (el caso de /documentos) mantiene el
/// comportamiento de siempre: todos los clientes visibles.
///
/// <paramref name="ClienteId"/>, <paramref name="TrabajadorId"/> y
/// <paramref name="TipoDocumentoIds"/> son el eje del selector de lote
/// (FiltroLoteDocumental, DEC-7) para Ambito=Trabajador —
/// ObtenerLoteReclamacionPorFiltroQuery los traduce aquí en vez de duplicar
/// el join: <paramref name="TrabajadorId"/> es la entidad concreta que elige
/// el selector ("todos los documentos de un trabajador en concreto"),
/// <paramref name="ClienteId"/> sigue acotando por titular de la
/// reclamación (uso de Centro 360, no del selector). Los tres opcionales y
/// sin efecto sobre los dos llamadores existentes (ReclamacionesTab, Centro
/// 360) que nunca los pasan.
///
/// <paramref name="IncluirPendientesSinFecha"/> añade, aparte de los que vencen, lo que se
/// PIDE sin fecha a la que anclarse: los documentos que faltan y los «Sin confirmar» sin
/// fecha (<see cref="LoteReclamacionClienteDto.PendientesSinFecha"/>; los decide
/// <see cref="IPendientesDeReclamacionService"/>). Falso por defecto: ReclamacionesTab y
/// los demás llamadores siguen viendo exactamente lo de siempre. Con él, un titular
/// que solo tiene pendientes sin fecha también aparece.
/// </summary>
[AreaDelEncargo("Reclamaciones")]
public record ObtenerLoteReclamacionQuery(
    Guid? CentroId = null, Guid? ClienteId = null, Guid? TrabajadorId = null, IReadOnlyList<Guid>? TipoDocumentoIds = null,
    bool IncluirPendientesSinFecha = false)
    : IRequest<IReadOnlyList<LoteReclamacionClienteDto>>
{
    /// <summary>
    /// Acota el lote a las filas marcadas en un listado; solo resta sobre el alcance. Nula, el lote de siempre. No se combina con los
    /// demás filtros de entidad. Es propiedad y no parámetro para que quien no la usa no dependa de su tipo.
    /// </summary>
    public SeleccionDeReclamacion? Seleccion { get; init; }
}

public class ObtenerLoteReclamacionQueryValidator : AbstractValidator<ObtenerLoteReclamacionQuery>
{
    public ObtenerLoteReclamacionQueryValidator() =>
        // Con una selección solo se admiten los Tipos y lo pendiente sin fecha: cualquier otro filtro, también uno futuro, se rechaza.
        RuleFor(q => q.Seleccion)
            .Must((q, seleccion) => q == new ObtenerLoteReclamacionQuery(
                TipoDocumentoIds: q.TipoDocumentoIds, IncluirPendientesSinFecha: q.IncluirPendientesSinFecha)
            { Seleccion = seleccion })
            .When(q => q.Seleccion is not null)
            .WithMessage("Una selección de filas no se combina con otro filtro de entidad.");
}

/// <param name="Destinatarios">
/// A quién le toca cada cosa según la agenda, con nombre, email y el motivo por
/// el que entra ("RLC/TC1", "Contacto predeterminado") — la pantalla los pinta
/// con casillas, así que necesita el ContactoId, no solo el email.
/// Vacío = perfil incompleto: no hay a quién reclamar y el envío se bloquea.
/// </param>
/// <param name="PendientesSinFecha">Solo con <c>IncluirPendientesSinFecha</c>: lo que se pide sin vencimiento (documentos que faltan, «Sin confirmar» sin fecha). Nulo/vacío = nada.</param>
public record LoteReclamacionClienteDto(
    Guid ClienteId,
    string RazonSocialCliente,
    DateTime? UltimaReclamacionFechaUtc,
    IReadOnlyList<DocumentoReclamableDto> Documentos,
    Guid? UltimaReclamacionConversacionId = null,
    IReadOnlyList<DestinatarioAgendaDto>? Destinatarios = null,
    IReadOnlyList<DocumentoPendienteDto>? PendientesSinFecha = null)
{
    /// <summary>Los Centros a los que se acotan los plazos del lote; el envío recibe los mismos. <c>null</c>, todos los visibles.</summary>
    public IReadOnlyList<Guid>? CentrosParaPlazos { get; init; }

    /// <summary>Los plazos que enseñan los documentos marcados, para confirmarlos en el envío.</summary>
    public IReadOnlyList<PlazoReclamado> PlazosDe(IReadOnlyCollection<Guid> documentoIds) =>
        DocumentoReclamableDto.PlazosDe(Documentos, documentoIds);

    /// <summary>Solo los contactos marcados en el Centro de Trabajo determinan el idioma del envío.</summary>
    public IdiomaPreferido IdiomaDe(IReadOnlyCollection<Guid> contactoIds) =>
        IdiomaReclamacion.DelGrupo((Destinatarios ?? []).Where(d => contactoIds.Contains(d.ContactoId)));
}

/// <param name="TrabajadorId">
/// Null en un lote de ámbito Empresa (ObtenerLoteReclamacionEmpresaQuery): un
/// documento de empresa no cuelga de ningún Trabajador, su propietario es la
/// Empresa titular del propio lote. Nunca null en el lote de Trabajador, donde
/// es justamente lo que distingue una fila de otra.
/// </param>
/// <param name="TrabajadorNombre">Null por el mismo motivo — las dos superficies ocultan la columna "Trabajador" cuando el lote es de ámbito Empresa.</param>
public record DocumentoReclamableDto(
    Guid DocumentoId,
    Guid? TrabajadorId,
    string? TrabajadorNombre,
    Guid TipoDocumentoId,
    string TipoDocumentoNombre,
    DateOnly FechaVencimiento,
    EstadoDocumento Estado,
    CentroConPlazo? Centro = null)
{
    /// <summary>El Tipo de documento con el Centro que adelanta la fecha, como lo nombra el correo.</summary>
    public string Rotulo => VentanaReclamacion.RotuloDocumento(TipoDocumentoNombre, Centro);

    /// <summary>
    /// El estado a <paramref name="plazo"/>. Un documento sin fecha propia sigue «Sin confirmar» hasta que el plazo del Centro
    /// está por vencer: nadie ha confirmado que valga, así que no se da por «Vigente» y la reclamación por acceso lo pide.
    /// </summary>
    internal static EstadoDocumento EstadoAl(DateOnly plazo, DateOnly? fechaPropia, DateOnly hoy, int umbralAmbarDias, int umbralRojoDias, int? toleranciaMensualDias = null)
    {
        var estado = CalculadoraEstadoDocumento.Calcular(VigenciaDocumento.VenceEl(plazo), hoy, umbralAmbarDias, umbralRojoDias, toleranciaMensualDias);
        return fechaPropia is null && estado == EstadoDocumento.Vigente ? EstadoDocumento.SinConfirmar : estado;
    }

    internal static IReadOnlyList<PlazoReclamado> PlazosDe(
        IReadOnlyList<DocumentoReclamableDto> documentos, IReadOnlyCollection<Guid> documentoIds) =>
        [.. documentos.Where(d => documentoIds.Contains(d.DocumentoId))
            .Select(d => new PlazoReclamado(d.DocumentoId, d.FechaVencimiento, d.Centro?.CentroId))];
}

public class ObtenerLoteReclamacionQueryHandler(
    IConfiguracionQueryContext configuracionContext,
    IDocumentosQueryContext documentosContext,
    ITiposDocumentoQueryContext tiposDocumentoContext,
    ITrabajadoresQueryContext trabajadoresContext,
    IAsignacionesQueryContext asignacionesContext,
    ICentrosQueryContext centrosContext,
    IEmpresasQueryContext empresasContext,
    IReclamacionesQueryContext reclamacionesContext,
    IAlcanceDatosService alcanceDatos,
    Contactos.IResolucionDestinatariosAgendaService resolucionDestinatarios,
    IPendientesDeReclamacionService pendientesDeReclamacion)
    : IRequestHandler<ObtenerLoteReclamacionQuery, IReadOnlyList<LoteReclamacionClienteDto>>
{
    public async Task<IReadOnlyList<LoteReclamacionClienteDto>> Handle(
        ObtenerLoteReclamacionQuery request, CancellationToken cancellationToken)
    {
        var trabajadorIdsVisibles = await alcanceDatos.ObtenerTrabajadorIdsVisiblesAsync(cancellationToken);
        var asignacionesReclamables = await AsignacionesReclamables.DeAsync(
            asignacionesContext.Asignaciones, centrosContext.Centros, alcanceDatos, cancellationToken);

        var parametros = await configuracionContext.LeerVigenciaAsync(tiposDocumentoContext, cancellationToken);
        var hoy = DiaDeNegocio.Hoy();
        var trabajadores = request.Seleccion?.Acotar(trabajadoresContext.Trabajadores) ?? trabajadoresContext.Trabajadores;
        var centros = request.Seleccion?.Acotar(centrosContext.Centros) ?? centrosContext.Centros;
        var clientesEmpresariales = request.Seleccion?.AcotarClientesEmpresariales(empresasContext.Empresas) ?? empresasContext.Empresas;

        var documentos = documentosContext.Documentos.Operativos()
            .Where(d => d.TrabajadorId != null && (request.TrabajadorId == null || d.TrabajadorId == request.TrabajadorId))
            .Where(d => trabajadorIdsVisibles == null || trabajadorIdsVisibles.Contains(d.TrabajadorId!.Value))
            .Where(d => request.TipoDocumentoIds == null || request.TipoDocumentoIds.Contains(d.TipoDocumentoId));
        if (request.Seleccion is not null)
            documentos = documentos.Where(d => trabajadores.Any(t => t.Id == d.TrabajadorId));

        IReadOnlyList<Guid>? centrosPedidos = request.CentroId is { } centroPedido ? [centroPedido] : null;
        if (request.Seleccion?.Origen is OrigenSeleccionReclamacion.Centros or OrigenSeleccionReclamacion.ClientesEmpresariales)
        {
            centrosPedidos = await (
                from asignacion in asignacionesReclamables
                where trabajadorIdsVisibles == null || trabajadorIdsVisibles.Contains(asignacion.TrabajadorId)
                join centro in centros on asignacion.CentroId equals centro.Id
                join titular in clientesEmpresariales on centro.ClienteId equals titular.Id
                select centro.Id).Distinct().ToListAsync(cancellationToken);
        }

        var adelantos = await pendientesDeReclamacion.LeerAdelantosAsync(
            documentos, null, hoy, centrosPedidos, cancellationToken);
        var filas = await (
            from documento in documentos.Reclamables(hoy, adelantos)
            join trabajador in trabajadores on documento.TrabajadorId!.Value equals trabajador.Id
            // Solo Tipos de ámbito Trabajador: la misma regla con la que el envío revalida (TiposDocumentoReclamablesDeTrabajador).
            join tipoDocumento in TiposDocumentoReclamablesDeTrabajador.De(tiposDocumentoContext.TiposDocumento)
                on documento.TipoDocumentoId equals tipoDocumento.Id
            // Asignación activa a un Centro visible con gestión CAE de un Cliente empresarial visible: LA condición del lote,
            // que reutilizan el envío a la Empresa empleadora y el «Reclamable» del Mes (AsignacionesReclamables).
            join asignacion in asignacionesReclamables
                on trabajador.Id equals asignacion.TrabajadorId
            join centro in centros on asignacion.CentroId equals centro.Id
            where request.CentroId == null || centro.Id == request.CentroId
            join cliente in clientesEmpresariales on centro.ClienteId equals cliente.Id
            where request.ClienteId == null || cliente.Id == request.ClienteId
            select new
            {
                cliente.Id,
                cliente.RazonSocial,
                DocumentoId = documento.Id,
                TrabajadorId = trabajador.Id,
                TrabajadorNombre = trabajador.Nombre + " " + trabajador.Apellidos,
                TipoDocumentoId = tipoDocumento.Id,
                TipoDocumentoNombre = tipoDocumento.Nombre,
                documento.FechaVencimiento
            })
            .Distinct()
            .ToListAsync(cancellationToken);

        // GetValueOrDefault sobre un Dictionary<Guid, DateTime> devolvería
        // DateTime.MinValue para un cliente sin reclamaciones previas, no
        // null — de ahí el valor explícitamente nullable aquí.
        //
        // ConversacionId es el de la ÚLTIMA reclamación, que es la que la
        // pestaña muestra ("Última reclamación: hace X"): null si esa salió sin
        // buzón conectado, o si es anterior a que existiera el vínculo.
        var ultimasReclamaciones = await reclamacionesContext.ReclamacionesDocumentales
            // Solo las de titular Cliente: desde que el titular es polimórfico,
            // las de titular Empresa traen ClienteId NULL y sin este filtro
            // caerían todas en un mismo grupo de clave nula, que después se
            // leería como "última reclamación" de un Cliente cualquiera.
            .Where(r => r.ClienteId != null)
            .GroupBy(r => r.ClienteId!.Value)
            .Select(g => new
            {
                ClienteId = g.Key,
                Ultima = (DateTime?)g.Max(r => r.FechaEnvioUtc),
                ConversacionId = g.OrderByDescending(r => r.FechaEnvioUtc).Select(r => r.ConversacionId).FirstOrDefault()
            })
            .ToDictionaryAsync(x => x.ClienteId, x => x, cancellationToken);

        // Cada Cliente empresarial recibe solo el plazo de sus Centros. La fecha propia sigue siendo válida para los demás.
        var documentosPorCliente = filas
            .Select(f => new { Fila = f, Centro = adelantos.ParaClienteEmpresarial(f.DocumentoId, f.Id) })
            .Where(x => VentanaReclamacion.EsReclamable(x.Centro?.Fecha ?? x.Fila.FechaVencimiento, hoy))
            .GroupBy(x => new { x.Fila.Id, x.Fila.RazonSocial })
            .Select(grupoCliente => (
                Cliente: grupoCliente.Key,
                Documentos: grupoCliente
                    .Select(x =>
                    {
                        var f = x.Fila;
                        var fecha = x.Centro?.Fecha ?? f.FechaVencimiento!.Value;
                        return new DocumentoReclamableDto(
                            f.DocumentoId, f.TrabajadorId, f.TrabajadorNombre, f.TipoDocumentoId, f.TipoDocumentoNombre, fecha,
                            DocumentoReclamableDto.EstadoAl(
                                fecha, f.FechaVencimiento, hoy, parametros.UmbralAmbarDias, parametros.UmbralRojoDias, parametros.Tolerancia(f.TipoDocumentoId)), x.Centro);
                    })
                    .OrderBy(d => d.FechaVencimiento)
                    .ToList()))
            .Where(x => x.Documentos.Count > 0)
            .ToList();

        // Lo que se pide sin vencimiento (falta, «Sin confirmar» sin fecha), solo si el llamador lo pide: un titular que solo
        // tiene eso también entra en el lote. Mismo alcance y mismo reparto por Cliente que lo de arriba.
        var pendientesPorCliente = request.IncluirPendientesSinFecha
            ? (request.Seleccion is { } seleccion
                ? await pendientesDeReclamacion.ListarDeSeleccionParaClientesAsync(seleccion, request.TipoDocumentoIds, cancellationToken)
                : await pendientesDeReclamacion.ListarParaClientesAsync(
                    request.CentroId, request.ClienteId, request.TrabajadorId is { } trabajadorPedido ? [trabajadorPedido] : null,
                    request.TipoDocumentoIds, cancellationToken))
                .ToDictionary(p => p.TitularId, p => p with
                {
                    Pendientes = [.. p.Pendientes.Where(d => d.DocumentoId is not { } id
                        || adelantos.ParaClienteEmpresarial(id, p.TitularId) is null)]
                })
            : new Dictionary<Guid, PendientesDeUnTitular>();

        var titulares = documentosPorCliente
            .Select(x => (x.Cliente.Id, x.Cliente.RazonSocial, x.Documentos))
            .Concat(pendientesPorCliente.Values
                .Where(p => documentosPorCliente.TrueForAll(x => x.Cliente.Id != p.TitularId))
                .Select(p => (Id: p.TitularId, RazonSocial: p.TitularNombre, Documentos: new List<DocumentoReclamableDto>())))
            .ToList();

        // Destinatarios desde la agenda, no desde los usuarios de portal (ver
        // IResolucionDestinatariosAgendaService): la vista previa debe enseñar
        // exactamente a quién va a salir el correo. Resuelto para todos los
        // Clientes del lote de una vez (ResolverParaClientesAsync) en vez de
        // uno por uno: con CentroId null (caso /documentos) esto puede ser un
        // Cliente por cada email de reclamación pendiente.
        var tipoDocumentoIdsPorCliente = titulares
            .ToDictionary(
                x => x.Id,
                IReadOnlyList<Guid> (x) => x.Documentos.Select(d => d.TipoDocumentoId)
                    .Concat(pendientesPorCliente.GetValueOrDefault(x.Id)?.Pendientes.Select(p => p.TipoDocumentoId) ?? [])
                    .Distinct().ToList());

        var destinatariosPorCliente = await resolucionDestinatarios.ResolverParaClientesAsync(
            request.CentroId, tipoDocumentoIdsPorCliente, cancellationToken);

        var resultado = titulares
            .Select(x =>
            {
                var ultima = ultimasReclamaciones.GetValueOrDefault(x.Id);
                return new LoteReclamacionClienteDto(
                    x.Id,
                    x.RazonSocial,
                    ultima?.Ultima,
                    x.Documentos,
                    ultima?.ConversacionId,
                    destinatariosPorCliente.GetValueOrDefault(x.Id, []),
                    pendientesPorCliente.GetValueOrDefault(x.Id)?.Pendientes ?? [])
                {
                    CentrosParaPlazos = centrosPedidos
                };
            })
            .ToList();

        return resultado
            .OrderByDescending(r => r.Documentos.Any(d => d.Estado == EstadoDocumento.Vencido))
            .ThenBy(r => r.RazonSocialCliente)
            .ToList();
    }
}
