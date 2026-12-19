using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Documentos;
using CaeManager.Application.Empresas;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Trabajadores;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Visitas.Queries.ObtenerDocumentacionVisita;

/// <summary>
/// Alimenta "Detalle de la visita": a diferencia de PestanaDocumentacion
/// (que lista TODOS los Documentos de una Empresa/Trabajador, sin importar
/// si tienen algo que ver con este Centro), aquí solo se muestra lo que
/// aplica al Centro de la visita — un Trabajador puede tener un Documento
/// vencido de un TipoDocumento que este Centro excluye explícitamente
/// (<c>TipoDocumentoCentro.Incluido = false</c>, Project-Hydra-Negocio/tecnico/docs/ux-audit/PLAN-EJECUCION-UX.md § 0.4),
/// y eso no debe interferir en esta vista.
///
/// La Comprobación previa y el desplegable de preparación muestran a todos los Trabajadores vinculados a la Visita y
/// su documentación aplicable si el Centro es visible (<see cref="AlcanceDatosServiceExtensions.CentroVisibleAsync"/>),
/// aunque queden fuera del Ámbito de Cartera del Gestor CAE. Esta vía de remedio evita indicar «sin pendientes» si hay
/// personas sin acreditar que van a entrar (decisión de producto del 2026-12-07 por prevención de riesgos laborales).
///
/// Incluye "Faltante" (documento obligatorio sin ningún Documento) tanto
/// para Empresa como para Trabajador — a diferencia de ObtenerAlertasQuery/
/// CalculoEstadoCentroService, que solo lo calculan para Trabajador; aquí sí
/// se extiende a Empresa a petición explícita del usuario para esta vista.
///
/// Un Documento en renuncia no cubre el requisito: si el Tipo es exigido y nada más lo cubre, se lista el Documento
/// (con su id y archivo) en estado «Faltante».
///
/// Cada sección viene pre-ordenada por severidad (Faltante, Vencido,
/// Urgente, Próximo, Vigente) y sin SinCaducidad — es el orden en el que el
/// Gestor CAE quiere verlos, y el peor estado de la sección es el primer
/// elemento tras ordenar.
/// </summary>
[AreaDelEncargo("Visitas")]
public record ObtenerDocumentacionVisitaQuery(Guid VisitaId) : IRequest<DocumentacionVisitaDto?>;

/// <param name="Cobertura">
/// Si el Tipo queda cubierto hasta el último día de la Visita con las condiciones de este Centro. Es del Tipo, no del
/// Documento: todos los del mismo Tipo y propietario llevan la misma. <c>Estado</c> y <c>FechaVencimiento</c> siguen
/// siendo los generales del Documento a día de hoy, y pueden no coincidir.
/// </param>
public record DocumentoVisitaItemDto(
    Guid? DocumentoId, Guid? TrabajadorId, Guid TipoDocumentoId, string TipoDocumentoNombre,
    EstadoDocumento Estado, DateOnly? FechaVencimiento, string? ArchivoUrl,
    CoberturaDeVisita Cobertura = CoberturaDeVisita.SinConfirmar);

/// <summary>Con el vencimiento de <see cref="ReglaBloqueoDeAcceso.VencimientoEfectivo"/>, el mismo del plan de alta de la Visita.</summary>
public enum CoberturaDeVisita
{
    /// <summary>No se sabe cuándo vence, y el Centro no impone periodicidad.</summary>
    SinConfirmar,
    /// <summary>Cubre hasta el último día, o el Tipo no se exige: el plan de alta tampoco pide nada por él.</summary>
    Cubierto,
    /// <summary>Ya venció para este Centro, o vence antes de que acabe la Visita.</summary>
    VenceAntes,
    Falta
}

public record SeccionDocumentacionDto(EstadoDocumento PeorEstado, IReadOnlyList<DocumentoVisitaItemDto> Documentos);

public record TrabajadorDocumentacionDto(
    Guid TrabajadorId, string NombreCompleto, string EmpleadorNombre, SeccionDocumentacionDto Documentacion);

/// <param name="RequiereGestionCae">
/// En un Centro sin gestión CAE no se exige nada: las secciones enseñan los Documentos que existan, y quien resuma no puede
/// leer en ellas ni «falta» ni «todo en orden».
/// </param>
/// <param name="TrabajadoresNoEncontrados">
/// Vinculados a la Visita que ya no se pueden leer (Trabajador eliminado): no están en <c>Trabajadores</c>, así que con
/// alguno no se puede afirmar que no falte nada.
/// </param>
public record DocumentacionVisitaDto(
    Guid EmpresaId, SeccionDocumentacionDto Empresa, IReadOnlyList<TrabajadorDocumentacionDto> Trabajadores,
    bool RequiereGestionCae = true, int TrabajadoresNoEncontrados = 0);

public class ObtenerDocumentacionVisitaQueryHandler(
    IVisitasQueryContext visitasContext,
    ICentrosQueryContext centrosContext,
    IDocumentosQueryContext documentosContext,
    ITiposDocumentoQueryContext tiposDocumentoContext,
    ITrabajadoresQueryContext trabajadoresContext,
    IEmpresasQueryContext empresasContext,
    IConfiguracionQueryContext configuracionContext,
    IAlcanceDatosService alcanceDatos)
    : IRequestHandler<ObtenerDocumentacionVisitaQuery, DocumentacionVisitaDto?>
{
    /// <param name="Requerido">
    /// Resolución completa (<see cref="ResolucionTipoDocumentoCentro"/>) — gobierna
    /// solo si se genera el placeholder "Faltante" cuando no hay Documento. El
    /// alcance de qué tipos se muestran en absoluto (incluidos los que ya tienen
    /// Documento) es más amplio, ver <see cref="Handle"/>.
    /// </param>
    private record TipoDocumentoAplicableDto(Guid Id, string Nombre, bool Requerido, int? PeriodicidadEspecialMeses, bool Archivado);

    public async Task<DocumentacionVisitaDto?> Handle(ObtenerDocumentacionVisitaQuery request, CancellationToken cancellationToken)
    {
        var visita = await visitasContext.Visitas
            .Where(v => v.Id == request.VisitaId)
            .Select(v => new { v.Id, v.CentroId, v.FechaFin })
            .FirstOrDefaultAsync(cancellationToken);

        if (visita is null) return null;
        if (!await alcanceDatos.CentroVisibleAsync(visita.CentroId, cancellationToken)) return null;

        var centro = await centrosContext.Centros
            .Where(c => c.Id == visita.CentroId)
            .Select(c => new { c.Id, c.EmpresaId, c.GestionCae })
            .FirstOrDefaultAsync(cancellationToken);

        if (centro is null) return null;

        // P1-X2: un Centro sin gestión CAE no exige nada — la vista puede
        // enseñar los Documentos que existan, pero nunca un «Faltante».
        var centroRequiereGestionCae = centro.GestionCae != Domain.Centros.ModalidadGestionCae.SinGestionCae;

        var trabajadorIds = await visitasContext.VisitasTrabajadores
            .Where(vt => vt.VisitaId == request.VisitaId)
            .Select(vt => vt.TrabajadorId)
            .Distinct()
            .ToListAsync(cancellationToken);

        var parametros = await configuracionContext.ParametrosSistema.SingleAsync(cancellationToken);
        var hoy = DiaDeNegocio.Hoy();

        var tipos = await tiposDocumentoContext.TiposDocumento
            .Where(t => t.AmbitoAplicacion == AmbitoAplicacion.Empresa || t.AmbitoAplicacion == AmbitoAplicacion.Trabajador)
            .Select(t => new { t.Id, t.Nombre, t.AmbitoAplicacion, CuentaParaCumplimiento = t.Requerido == RequisitoDocumental.Si, t.TiposContratacionDeSerie, t.Archivado })
            .ToListAsync(cancellationToken);

        var tipoIdsRelevantes = tipos.Select(t => t.Id).ToHashSet();
        var filasDelCentro = (await tiposDocumentoContext.TiposDocumentoCentros
            .Where(tc => tipoIdsRelevantes.Contains(tc.TipoDocumentoId) && tc.CentroId == centro.Id)
            .ToListAsync(cancellationToken))
            .ToDictionary(tc => (tc.TipoDocumentoId, tc.CentroId));

        // Alcance de qué tipos entran en esta vista en absoluto (incluye los que ya
        // tienen Documento, no solo los obligatorios) — por defecto todos entran,
        // salvo que este Centro los excluya explícitamente (Incluido=false). Más
        // permisivo a propósito que ResolucionTipoDocumentoCentro.Aplica (que exige
        // EsObligatorio sin fila explícita): un Documento Vigente de un tipo no
        // obligatorio sigue siendo información relevante para la visita.
        bool EnAlcanceDelCentro(Guid tipoDocumentoId) =>
            !filasDelCentro.TryGetValue((tipoDocumentoId, centro.Id), out var fila) || fila.Incluido;

        int? PeriodicidadDelCentro(Guid tipoDocumentoId) =>
            filasDelCentro.TryGetValue((tipoDocumentoId, centro.Id), out var fila) ? fila.PeriodicidadEspecialMeses : null;

        var tiposEmpresa = tipos
            .Where(t => t.AmbitoAplicacion == AmbitoAplicacion.Empresa && EnAlcanceDelCentro(t.Id))
            .Select(t => new TipoDocumentoAplicableDto(t.Id, t.Nombre, centroRequiereGestionCae && ResolucionTipoDocumentoCentro.Aplica(filasDelCentro, t.Id, centro.Id, t.CuentaParaCumplimiento), PeriodicidadDelCentro(t.Id), t.Archivado))
            .ToList();
        // Lo que se exige de serie a cada Trabajador depende de su tipo de contratación (serie documental, decisión
        // 2026-10-16): el alcance de lo que se muestra es el mismo para todos, y solo cambia qué se echa en falta.
        IReadOnlyList<TipoDocumentoAplicableDto> TiposTrabajadorPara(TipoContratacion tipoContratacion) => tipos
            .Where(t => t.AmbitoAplicacion == AmbitoAplicacion.Trabajador && EnAlcanceDelCentro(t.Id))
            .Select(t => new TipoDocumentoAplicableDto(t.Id, t.Nombre, centroRequiereGestionCae && ResolucionTipoDocumentoCentro.Aplica(
                filasDelCentro, t.Id, centro.Id, t.CuentaParaCumplimiento, t.TiposContratacionDeSerie, tipoContratacion), PeriodicidadDelCentro(t.Id), t.Archivado))
            .ToList();

        var tipoIdsDeTrabajador = tipos
            .Where(t => t.AmbitoAplicacion == AmbitoAplicacion.Trabajador && EnAlcanceDelCentro(t.Id)).Select(t => t.Id).ToList();

        var seccionEmpresa = ConstruirSeccion(
            await LeerDocumentosAsync(documentosContext.Documentos.Operativos().Where(d => d.EmpresaId == centro.EmpresaId),
                tiposEmpresa.Select(t => t.Id).ToList(), cancellationToken),
            tiposEmpresa, trabajadorId: null, visita.FechaFin, hoy, parametros.UmbralAmbarDias, parametros.UmbralRojoDias);

        var trabajadores = await ConstruirTrabajadoresAsync(
            trabajadorIds, tipoIdsDeTrabajador, TiposTrabajadorPara, visita.FechaFin, hoy, parametros.UmbralAmbarDias, parametros.UmbralRojoDias, cancellationToken);

        return new DocumentacionVisitaDto(centro.EmpresaId, seccionEmpresa, trabajadores, centroRequiereGestionCae, trabajadorIds.Count - trabajadores.Count);
    }

    private sealed record DocumentoLeido(
        Guid Id, Guid? TrabajadorId, Guid TipoDocumentoId, EstadoVigenciaDocumento EstadoVigencia, DateOnly? FechaVencimiento,
        string? ArchivoUrl, bool EsRenuncia, DateOnly FechaEmision);

    private static async Task<List<DocumentoLeido>> LeerDocumentosAsync(
        IQueryable<Documento> documentos, List<Guid> tipoIds, CancellationToken cancellationToken) =>
        tipoIds.Count == 0 ? [] : await documentos
            .Where(d => tipoIds.Contains(d.TipoDocumentoId))
            .Select(d => new DocumentoLeido(d.Id, d.TrabajadorId, d.TipoDocumentoId, d.EstadoVigencia, d.FechaVencimiento, d.ArchivoUrl, d.EsRenuncia, d.FechaEmision))
            .ToListAsync(cancellationToken);

    /// <summary>Basta un Documento que cubra; si ninguno cubre, uno sin confirmar podría hacerlo. Una renuncia no cubre.</summary>
    private static CoberturaDeVisita CoberturaDe(TipoDocumentoAplicableDto tipo, IEnumerable<DocumentoLeido> delTipo, DateOnly fechaFin)
    {
        // Un Tipo archivado no admite altas: pedirlo sería pedir algo que no se puede cumplir.
        if (!tipo.Requerido || tipo.Archivado)
            return CoberturaDeVisita.Cubierto;

        var coberturas = delTipo.Where(d => !d.EsRenuncia).Select(d =>
        {
            var vigencia = VigenciaDocumento.Rehidratar(d.EstadoVigencia, d.FechaVencimiento);
            if (ReglaBloqueoDeAcceso.VencimientoEfectivo(new DocumentoParaAcceso(vigencia, d.FechaEmision), tipo.PeriodicidadEspecialMeses) is { } vence)
                return vence >= fechaFin ? CoberturaDeVisita.Cubierto : CoberturaDeVisita.VenceAntes;
            return vigencia.Estado == EstadoVigenciaDocumento.NoCaduca ? CoberturaDeVisita.Cubierto : CoberturaDeVisita.SinConfirmar;
        }).ToHashSet();

        if (coberturas.Count == 0)
            return CoberturaDeVisita.Falta;
        return coberturas.Contains(CoberturaDeVisita.Cubierto) ? CoberturaDeVisita.Cubierto
            : coberturas.Contains(CoberturaDeVisita.SinConfirmar) ? CoberturaDeVisita.SinConfirmar : CoberturaDeVisita.VenceAntes;
    }

    private static SeccionDocumentacionDto ConstruirSeccion(
        IEnumerable<DocumentoLeido> documentosDelPropietario,
        IReadOnlyList<TipoDocumentoAplicableDto> tiposAplicables,
        Guid? trabajadorId, DateOnly fechaFin,
        DateOnly hoy, int umbralAmbarDias, int umbralRojoDias)
    {
        var tiposPorId = tiposAplicables.ToDictionary(t => t.Id);
        if (tiposPorId.Count == 0)
            return new SeccionDocumentacionDto(EstadoDocumento.Vigente, []);

        var documentos = documentosDelPropietario.Where(d => tiposPorId.ContainsKey(d.TipoDocumentoId)).ToList();

        // Una renuncia (Documento.EsRenuncia, decisión del 2026-10-17) nunca es conforme ni sustituye al apto: no cubre el
        // requisito (criterio de la evaluación de acceso del Centro y de PlanAltaVisita, que dispara la Gestión), pero el
        // Gestor CAE la sigue viendo, con su documento, para decidir.
        var tipoIdsConDocumento = documentos.Where(d => !d.EsRenuncia).Select(d => d.TipoDocumentoId).ToHashSet();

        var documentosPorTipo = documentos.ToLookup(d => d.TipoDocumentoId);
        var coberturas = tiposAplicables.ToDictionary(t => t.Id, t => CoberturaDe(t, documentosPorTipo[t.Id], fechaFin));

        var items = new List<DocumentoVisitaItemDto>();

        foreach (var documento in documentos)
        {
            var estado = CalculadoraEstadoDocumento.Calcular(
                documento.EstadoVigencia, documento.FechaVencimiento, hoy, umbralAmbarDias, umbralRojoDias);
            // Una renuncia en un Tipo exigido que ningún otro Documento cubre cuenta como requisito sin cubrir.
            if (documento.EsRenuncia && tiposPorId[documento.TipoDocumentoId].Requerido && !tipoIdsConDocumento.Contains(documento.TipoDocumentoId))
                estado = EstadoDocumento.Faltante;
            // Solo se omite lo confirmado como que no caduca; lo sin confirmar se lista.
            if (estado == EstadoDocumento.SinCaducidad) continue;

            items.Add(new DocumentoVisitaItemDto(
                documento.Id, trabajadorId, documento.TipoDocumentoId, tiposPorId[documento.TipoDocumentoId].Nombre,
                estado, documento.FechaVencimiento, documento.ArchivoUrl, coberturas[documento.TipoDocumentoId]));
        }

        foreach (var tipo in tiposAplicables)
        {
            if (!tipo.Requerido) continue;
            // La renuncia ya salió arriba como «Faltante», con su Documento: no se duplica con el marcador sin Documento.
            if (tipoIdsConDocumento.Contains(tipo.Id) || documentos.Any(d => d.TipoDocumentoId == tipo.Id)) continue;

            items.Add(new DocumentoVisitaItemDto(null, trabajadorId, tipo.Id, tipo.Nombre, EstadoDocumento.Faltante, null, null, coberturas[tipo.Id]));
        }

        var ordenados = items.OrderBy(i => SeveridadEstadoDocumento.Rango(i.Estado)).ThenBy(i => i.TipoDocumentoNombre).ToList();
        var peorEstado = ordenados.Count > 0 ? ordenados[0].Estado : EstadoDocumento.Vigente;

        return new SeccionDocumentacionDto(peorEstado, ordenados);
    }

    private async Task<IReadOnlyList<TrabajadorDocumentacionDto>> ConstruirTrabajadoresAsync(
        IReadOnlyList<Guid> trabajadorIds, List<Guid> tipoIdsDeTrabajador, Func<TipoContratacion, IReadOnlyList<TipoDocumentoAplicableDto>> tiposTrabajadorPara,
        DateOnly fechaFin, DateOnly hoy, int umbralAmbarDias, int umbralRojoDias, CancellationToken cancellationToken)
    {
        if (trabajadorIds.Count == 0) return [];

        var trabajadores = await (
            from trabajador in trabajadoresContext.Trabajadores
            where trabajadorIds.Contains(trabajador.Id)
            join empresa in empresasContext.Empresas on trabajador.EmpresaId equals empresa.Id into empresasCoincidentes
            from empresa in empresasCoincidentes.DefaultIfEmpty()
            join subcontrata in empresasContext.Empresas on trabajador.SubcontrataId equals subcontrata.Id into subcontratasCoincidentes
            from subcontrata in subcontratasCoincidentes.DefaultIfEmpty()
            orderby trabajador.Apellidos, trabajador.Nombre
            select new
            {
                trabajador.Id,
                Nombre = trabajador.Nombre + " " + trabajador.Apellidos,
                trabajador.TipoContratacion,
                EmpleadorNombre = empresa != null ? empresa.RazonSocial : (subcontrata != null ? subcontrata.RazonSocial : "—")
            })
            .ToListAsync(cancellationToken);

        // Una sola lectura para todos: en la bandeja esta consulta se repite cada vez que se abre o se refresca un hilo con Visita.
        var idsLeidos = trabajadores.Select(t => t.Id).ToList();
        var documentosPorTrabajador = (await LeerDocumentosAsync(
                documentosContext.Documentos.Operativos().Where(d => d.TrabajadorId != null && idsLeidos.Contains(d.TrabajadorId.Value)),
                tipoIdsDeTrabajador, cancellationToken))
            .ToLookup(d => d.TrabajadorId!.Value);

        var resultado = new List<TrabajadorDocumentacionDto>();
        foreach (var trabajador in trabajadores)
        {
            var seccion = ConstruirSeccion(
                documentosPorTrabajador[trabajador.Id],
                tiposTrabajadorPara(trabajador.TipoContratacion), trabajador.Id, fechaFin, hoy, umbralAmbarDias, umbralRojoDias);

            resultado.Add(new TrabajadorDocumentacionDto(trabajador.Id, trabajador.Nombre, trabajador.EmpleadorNombre, seccion));
        }

        return resultado;
    }
}
