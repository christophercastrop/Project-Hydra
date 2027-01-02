using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Application.Asignaciones;
using CaeManager.Application.Asignaciones.Queries.ObtenerAsignacionesDocumentacionPorCentro;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Documentos;
using CaeManager.Application.Documentos.SituacionEnCentro;
using CaeManager.Application.Empresas;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Documentos;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Trabajadores.Queries.ObtenerDocumentacionPorCentroDeTrabajador;

/// <summary>
/// Alimenta el ámbito "Documentación por centro" de Trabajador 360 (Parte
/// XVI PROMPT 04) — la inversa de <see cref="ObtenerAsignacionesDocumentacionPorCentroQuery"/>:
/// esa va indexada por Centro (todos sus trabajadores), esta va indexada por
/// Trabajador (todos sus centros). Reutiliza la misma semántica de
/// resolución (<see cref="ResolucionTipoDocumentoCentro"/>,
/// <see cref="CalculadoraEstadoDocumento"/>, mismo <see cref="DocumentoRequeridoDto"/>)
/// en vez de reimplementarla — cada centro puede exigir un catálogo
/// distinto. Proyecto 360 restringe el cálculo a un Centro y pide juntos sus técnicos activos.
/// </summary>
[AreaDelEncargo("Trabajadores")]
public record ObtenerDocumentacionPorCentroDeTrabajadorQuery(Guid TrabajadorId)
    : IRequest<IReadOnlyList<CentroDocumentacionTrabajadorDto>>
{
    public Guid? CentroId { get; init; }
    public IReadOnlyCollection<Guid> TrabajadorIdsAdicionales { get; init; } = [];
}

/// <param name="Documentos">
/// Lo que el Trabajador tiene pendiente o por revisar en ese Centro: no lista «Sin caducidad», que no es un requisito
/// pendiente, así que NO sirve para contar el cumplimiento — para eso está <paramref name="Cumplimiento"/>.
/// </param>
/// <param name="Cumplimiento">
/// Contexto <see cref="ContextoCumplimiento.Trabajador"/> en este Centro, medido por <see cref="CumplimientoDocumental"/>
/// sobre TODOS los pares exigidos (incluidos los «Sin caducidad», que entran como requeridos y al día). El % de
/// Trabajador 360 es la suma de estas fracciones. No incluye el Pendiente en la plataforma: cada porcentaje mide su
/// contexto (decisión 2026-10-03) y la acreditación en la plataforma es del Centro.
/// </param>
/// <param name="CumplimientoEnElCentro">
/// Lo que este Trabajador aporta al % del Centro: la misma fracción pero en contexto <see cref="ContextoCumplimiento.Centro"/>,
/// o sea con el Pendiente en la plataforma de un tipo que el Centro marca «bloquea el acceso» sin contar como al día
/// (decisión 2026-10-10). Es el «n de m exigidos correctos» de la fila de cada Centro: coincide con la fracción de este
/// Trabajador en la vista de Asignaciones del Centro y con el bloqueo de personas.
/// </param>
public record CentroDocumentacionTrabajadorDto(
    Guid AsignacionId, Guid CentroId, string CentroNombre, Guid ClienteId, string ClienteRazonSocial,
    DateOnly FechaAlta, EstadoDocumento PeorEstado, IReadOnlyList<DocumentoRequeridoDto> Documentos,
    FraccionCumplimiento Cumplimiento, FraccionCumplimiento CumplimientoEnElCentro)
{
    /// <summary>Identifica la fila en la lectura conjunta de los técnicos de un Centro.</summary>
    public Guid? TrabajadorId { get; init; }
}

public class ObtenerDocumentacionPorCentroDeTrabajadorQueryHandler(
    IAsignacionesQueryContext asignacionesContext,
    ICentrosQueryContext centrosContext,
    IEmpresasQueryContext empresasContext,
    ITiposDocumentoQueryContext tiposDocumentoContext,
    IDocumentosQueryContext documentosContext,
    IConfiguracionQueryContext configuracionContext,
    ITrabajadoresQueryContext trabajadoresContext,
    IAlcanceDatosService alcanceDatos,
    ISituacionDocumentosEnCentrosService situacionDocumentos)
    : IRequestHandler<ObtenerDocumentacionPorCentroDeTrabajadorQuery, IReadOnlyList<CentroDocumentacionTrabajadorDto>>
{
    public async Task<IReadOnlyList<CentroDocumentacionTrabajadorDto>> Handle(
        ObtenerDocumentacionPorCentroDeTrabajadorQuery request, CancellationToken cancellationToken)
    {
        var solicitados = new HashSet<Guid> { request.TrabajadorId };
        if (request.CentroId is not null)
            solicitados.UnionWith(request.TrabajadorIdsAdicionales);
        var visibles = await alcanceDatos.ObtenerTrabajadorIdsVisiblesAsync(cancellationToken);
        if (visibles is not null)
            solicitados.IntersectWith(visibles);
        if (solicitados.Count == 0)
            return [];
        var idsVisibles = solicitados.ToArray();

        // Ver al Trabajador no da acceso a todos sus Centros (ASVS 4.0.3 V4.2.1): un Trabajador visible por un Centro
        // de la Asignación de Cartera, o del Cliente empresarial del usuario, puede tener además Asignaciones en Centros
        // que el usuario no ve, y listarlas revelaría esos Centros, su Cliente empresarial y la Plataforma CAE y el estado
        // de sus acreditaciones. Mismo criterio que el filtro por Centro de ObtenerTrabajadoresQuery. null = sin
        // restricción; lista vacía = ningún Centro (fallo cerrado).
        var centrosVisibles = await alcanceDatos.ObtenerCentroIdsVisiblesAsync(cancellationToken);

        var asignaciones = await (
            from asignacion in asignacionesContext.Asignaciones
            join centro in centrosContext.Centros on asignacion.CentroId equals centro.Id
            join cliente in empresasContext.Empresas on centro.ClienteId equals cliente.Id
            where idsVisibles.Contains(asignacion.TrabajadorId) && asignacion.FechaBaja == null
            where request.CentroId == null || asignacion.CentroId == request.CentroId
            where centrosVisibles == null || centrosVisibles.Contains(asignacion.CentroId)
            orderby centro.Nombre
            select new
            {
                AsignacionId = asignacion.Id,
                asignacion.TrabajadorId,
                CentroId = centro.Id,
                CentroNombre = centro.Nombre,
                ClienteEmpresarialId = cliente.Id,
                ClienteRazonSocial = cliente.RazonSocial,
                asignacion.FechaAlta
            })
            .ToListAsync(cancellationToken);

        if (asignaciones.Count == 0)
            return [];

        var centroIds = asignaciones.Select(a => a.CentroId).Distinct().ToList();
        var trabajadorIds = asignaciones.Select(a => a.TrabajadorId).Distinct().ToList();

        // P1-X2: la Asignación a un Centro sin gestión CAE se sigue viendo, pero
        // no exige ningún tipo.
        var sinGestionCae = await CentrosSinGestionCae.FiltrarAsync(centrosContext, centroIds, cancellationToken);

        var tiposCandidatos = await tiposDocumentoContext.TiposDocumento
            .Where(t => t.AmbitoAplicacion == AmbitoAplicacion.Trabajador)
            .Select(t => new { t.Id, t.Nombre, t.Archivado, CuentaParaCumplimiento = t.Requerido == RequisitoDocumental.Si, t.TiposContratacionDeSerie })
            .ToListAsync(cancellationToken);
        var tipoIdsCandidatos = tiposCandidatos.Select(t => t.Id).ToHashSet();

        // Cada Trabajador mantiene la serie documental de su propio tipo de contratación.
        var contrataciones = await trabajadoresContext.Trabajadores
            .Where(t => trabajadorIds.Contains(t.Id))
            .Select(t => new { t.Id, t.TipoContratacion })
            .ToDictionaryAsync(t => t.Id, t => t.TipoContratacion, cancellationToken);
        // Como FirstAsync en la lectura individual, falla antes de leer documentos si el filtro global
        // oculta un Trabajador con Asignación activa. Proyecto 360 puede entonces aislar la fila afectada.
        if (contrataciones.Count != trabajadorIds.Count)
            throw new InvalidOperationException("Falta el Trabajador de una Asignación activa.");

        // Sin rastreo: el contexto vive lo que el circuito y devolvería la fila de la primera lectura, no la de la base.
        var filasDeLosCentros = (await tiposDocumentoContext.TiposDocumentoCentros.AsNoTracking()
            .Where(tc => tipoIdsCandidatos.Contains(tc.TipoDocumentoId) && centroIds.Contains(tc.CentroId))
            .ToListAsync(cancellationToken))
            .ToDictionary(tc => (tc.TipoDocumentoId, tc.CentroId));

        var documentos = await documentosContext.Documentos.Operativos()
            .Where(d => d.TrabajadorId != null && trabajadorIds.Contains(d.TrabajadorId.Value) && tipoIdsCandidatos.Contains(d.TipoDocumentoId))
            .Select(d => new { d.Id, d.TrabajadorId, d.TipoDocumentoId, d.EstadoVigencia, d.FechaVencimiento, d.FechaEmision, d.CreadoEnUtc, d.EsRenuncia })
            .ToListAsync(cancellationToken);

        var parametros = await configuracionContext.LeerVigenciaAsync(tiposDocumentoContext, cancellationToken);
        var hoy = DiaDeNegocio.Hoy();

        // «En tolerancia» es un estado de contexto: la tolerancia que rige en cada Centro (la suya, o la de su Cliente
        // empresarial titular) decide si un vencido todavía vale para acceder. El estado de vigencia del Documento no cambia.
        var toleranciasDeClientes = await VigenciaEnCentro.CargarToleranciasDeClientesAsync(
            tiposDocumentoContext,
            asignaciones.Select(a => a.ClienteEmpresarialId).Distinct().ToList(),
            tipoIdsCandidatos,
            cancellationToken);

        // Un documento efectivo por Trabajador y tipo, también cuando hay duplicados sin resolver.
        var documentosPorTipo = DocumentoEfectivo.UnoPorClave(
            documentos, d => (d.TrabajadorId!.Value, d.TipoDocumentoId), d => d.EstadoVigencia, d => d.FechaVencimiento, d => d.FechaEmision, d => d.CreadoEnUtc, d => d.Id, d => d.EsRenuncia, hoy);

        // Segunda línea de cada documento: cada grupo fija un Centro, así que el estado en la plataforma es el de los
        // canales de ESE Centro (el mismo documento puede estar aceptado en uno y sin subir en otro). Una carga para
        // todos los Centros del Trabajador.
        var situacion = await situacionDocumentos.CargarAsync(
            centroIds,
            documentosPorTipo.Values.Select(d => d.Id).ToList(),
            trabajadorIds,
            tipoIdsCandidatos,
            cancellationToken);

        // Pendiente en la plataforma (decisión 2026-10-10): la MISMA carga que el % del Centro, la causa del estado y el
        // bloqueo de personas (PendientesEnPlataformaDeCentros). Solo baja el cumplimiento en el Centro el Pendiente de un
        // tipo que ese Centro marca «bloquea el acceso». Un Centro sin gestión CAE no exige nada, así que no se consulta.
        var centroIdsConGestionCae = centroIds.Where(id => !sinGestionCae.Contains(id)).ToList();
        var pendientesQueBajanElPorcentaje = (await PendientesEnPlataformaDeCentros.CargarAsync(
                centrosContext, documentosContext, tiposDocumentoContext, trabajadoresContext, asignacionesContext.Asignaciones,
                centroIdsConGestionCae, hoy, cancellationToken, soloTrabajadores: trabajadorIds, vigencia: parametros))
            .Where(p => p.TrabajadorId != null && p.BloqueaAcceso)
            .Select(p => (p.CentroId, p.TrabajadorId!.Value, p.TipoDocumentoId))
            .ToHashSet();

        var resultado = new List<CentroDocumentacionTrabajadorDto>();

        foreach (var asignacion in asignaciones)
        {
            var tipoContratacion = contrataciones[asignacion.TrabajadorId];
            var tiposRequeridos = tiposCandidatos
                .Where(t => !sinGestionCae.Contains(asignacion.CentroId)
                    && ResolucionTipoDocumentoCentro.Aplica(
                        filasDeLosCentros, t.Id, asignacion.CentroId, t.CuentaParaCumplimiento, t.TiposContratacionDeSerie, tipoContratacion))
                .ToList();

            var items = new List<DocumentoRequeridoDto>();
            var estadosDeLosPares = new List<(EstadoDocumento Estado, bool EsRenuncia)>();
            var paresEnElCentro = new List<ParDocumentalExigido>();

            ParDocumentalExigido Par(Guid tipoId, EstadoDocumento estadoDelPar, bool esRenuncia) => new(
                asignacion.CentroId, asignacion.ClienteEmpresarialId, EmpresaId: null, asignacion.TrabajadorId, tipoId, estadoDelPar,
                pendientesQueBajanElPorcentaje.Contains((asignacion.CentroId, asignacion.TrabajadorId, tipoId)), esRenuncia);

            foreach (var tipo in tiposRequeridos)
            {
                if (!documentosPorTipo.TryGetValue((asignacion.TrabajadorId, tipo.Id), out var documento))
                {
                    items.Add(new DocumentoRequeridoDto(
                        null, tipo.Id, tipo.Nombre, EstadoDocumento.Faltante, null,
                        UltimaReclamacion: situacion.UltimaReclamacionDeAusente(asignacion.TrabajadorId, tipo.Id)));
                    estadosDeLosPares.Add((EstadoDocumento.Faltante, false));
                    paresEnElCentro.Add(Par(tipo.Id, EstadoDocumento.Faltante, esRenuncia: false));
                    continue;
                }

                // El estado y la fecha son los que valen en este Centro, con la misma regla que su estado y su porcentaje.
                filasDeLosCentros.TryGetValue((tipo.Id, asignacion.CentroId), out var filaDelCentro);
                var (estado, vence) = VencimientoEnCentro.Situacion(
                    documento.EstadoVigencia, documento.FechaVencimiento, documento.FechaEmision, documento.EsRenuncia,
                    VencimientoEnCentro.PlazoMeses(filaDelCentro, tipo.Archivado), hoy, parametros.UmbralAmbarDias, parametros.UmbralRojoDias, parametros.Tolerancia(tipo.Id));
                // La tolerancia contextual no entra en el porcentaje.
                estadosDeLosPares.Add((estado, documento.EsRenuncia));
                paresEnElCentro.Add(Par(tipo.Id, estado, documento.EsRenuncia));
                // Solo se omite lo confirmado como que no caduca; lo sin confirmar se lista.
                if (estado == EstadoDocumento.SinCaducidad) continue;

                var condiciones = VigenciaEnCentro.Condiciones(
                    filaDelCentro,
                    toleranciasDeClientes.TryGetValue((asignacion.ClienteEmpresarialId, tipo.Id), out var delCliente) ? delCliente : null);
                var (estadoEnCentro, enToleranciaHasta) = VigenciaEnCentro.Aplicar(
                    estado, documento.EstadoVigencia, documento.FechaVencimiento, documento.FechaEmision, condiciones, hoy);

                items.Add(new DocumentoRequeridoDto(
                    documento.Id, tipo.Id, tipo.Nombre, estadoEnCentro, vence, EnToleranciaHasta: enToleranciaHasta,
                    AcreditacionesEnElCentro: situacion.AcreditacionesEn(asignacion.CentroId, documento.Id),
                    UltimaReclamacion: situacion.UltimaReclamacionDe(documento.Id),
                    AdelantoReclamable: PlazoReclamacion.AdelantoEnCentro(
                        documento.EstadoVigencia, documento.FechaVencimiento, documento.FechaEmision,
                        documento.EsRenuncia, tipo.Archivado, condiciones, hoy)));
            }

            var ordenados = items.OrderBy(i => SeveridadEstadoDocumento.Rango(i.Estado)).ThenBy(i => i.TipoDocumentoNombre).ToList();
            var peorEstado = ordenados.Count > 0 ? ordenados[0].Estado : EstadoDocumento.Vigente;

            resultado.Add(new CentroDocumentacionTrabajadorDto(
                asignacion.AsignacionId, asignacion.CentroId, asignacion.CentroNombre, asignacion.ClienteEmpresarialId, asignacion.ClienteRazonSocial,
                asignacion.FechaAlta, peorEstado, ordenados, CumplimientoDocumental.Evaluar(estadosDeLosPares),
                CumplimientoDocumental.Evaluar(paresEnElCentro, ContextoCumplimiento.Centro))
            {
                TrabajadorId = request.CentroId is null ? null : asignacion.TrabajadorId
            });
        }

        return resultado;
    }
}
