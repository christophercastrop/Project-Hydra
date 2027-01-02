using CaeManager.Application.Documentos;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Visitas.Queries.ObtenerDocumentacionVisita;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Trabajadores;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Visitas;

/// <param name="EmpresaId">La Empresa del Centro, cuya documentación también cuenta en la Visita.</param>
/// <param name="RequiereGestionCae">Un Centro sin gestión CAE no exige nada (P1-X2): enseña lo que exista, nunca un «Faltante».</param>
public sealed record CentroDeLaVisita(Guid Id, Guid EmpresaId, bool RequiereGestionCae);

/// <summary>
/// <b>Punto único</b> de qué documentación cuenta en una Visita y cuándo está en regla. Lo usan el detalle
/// (<see cref="ObtenerDocumentacionVisitaQuery"/>) y el listado (<c>ObtenerVisitasQuery</c>), para que la fila y su panel
/// digan siempre lo mismo.
///
/// Se carga de una vez para todos los Centros, Empresas y Trabajadores de la página: las lecturas no crecen con las Visitas.
/// </summary>
public sealed class DocumentacionExigidaEnVisita
{
    private sealed record TipoLeido(
        Guid Id, string Nombre, AmbitoAplicacion AmbitoAplicacion, bool CuentaParaCumplimiento, TiposContratacion TiposContratacionDeSerie, bool Archivado, bool Mensual);

    private sealed record DocumentoLeido(
        Guid Id, Guid PropietarioId, Guid TipoDocumentoId, EstadoVigenciaDocumento EstadoVigencia, DateOnly? FechaVencimiento,
        string? ArchivoUrl, bool EsRenuncia, DateOnly FechaEmision);

    /// <param name="Requerido">
    /// Resolución completa (<see cref="ResolucionTipoDocumentoCentro"/>): gobierna solo si se genera el «Faltante» cuando no hay
    /// Documento. Los Tipos que se muestran, incluidos los que ya tienen Documento, son más (<see cref="EnAlcanceDelCentro"/>).
    /// </param>
    private sealed record TipoAplicable(Guid Id, string Nombre, bool Requerido, int? PeriodicidadEspecialMeses, bool Archivado, int? ToleranciaMensualDias);

    private readonly IReadOnlyList<TipoLeido> _tipos;
    private readonly IReadOnlyDictionary<(Guid TipoDocumentoId, Guid CentroId), bool> _incluidos;
    private readonly IReadOnlyDictionary<(Guid TipoDocumentoId, Guid CentroId), int?> _periodicidades;
    private readonly ILookup<Guid, DocumentoLeido> _porEmpresa;
    private readonly ILookup<Guid, DocumentoLeido> _porTrabajador;
    private readonly DateOnly _hoy;
    private readonly ParametroSistema _parametros;
    private readonly Dictionary<(CentroDeLaVisita Centro, TipoContratacion? Contratacion), IReadOnlyDictionary<Guid, TipoAplicable>> _aplicables = [];

    private DocumentacionExigidaEnVisita(
        IReadOnlyList<TipoLeido> tipos, IReadOnlyDictionary<(Guid, Guid), bool> incluidos, IReadOnlyDictionary<(Guid, Guid), int?> periodicidades,
        ILookup<Guid, DocumentoLeido> porEmpresa, ILookup<Guid, DocumentoLeido> porTrabajador, DateOnly hoy, ParametroSistema parametros)
    {
        (_tipos, _incluidos, _periodicidades) = (tipos, incluidos, periodicidades);
        (_porEmpresa, _porTrabajador, _hoy, _parametros) = (porEmpresa, porTrabajador, hoy, parametros);
    }

    public static async Task<DocumentacionExigidaEnVisita> CargarAsync(
        ITiposDocumentoQueryContext tiposDocumentoContext, IDocumentosQueryContext documentosContext,
        IReadOnlyCollection<Guid> centroIds, IReadOnlyCollection<Guid> empresaIds, IReadOnlyCollection<Guid> trabajadorIds,
        DateOnly hoy, ParametroSistema parametros, CancellationToken cancellationToken)
    {
        var tipos = await tiposDocumentoContext.TiposDocumento
            .Where(t => t.AmbitoAplicacion == AmbitoAplicacion.Empresa || t.AmbitoAplicacion == AmbitoAplicacion.Trabajador)
            .Select(t => new TipoLeido(t.Id, t.Nombre, t.AmbitoAplicacion, t.Requerido == RequisitoDocumental.Si, t.TiposContratacionDeSerie, t.Archivado, t.VigenciaMeses == 1))
            .ToListAsync(cancellationToken);

        // Proyectadas, no como entidades: el contexto vive lo que el circuito, y una fila que ya rastreara volvería con los
        // valores de entonces aunque otra persona hubiera cambiado la exigencia.
        var delCentro = await tiposDocumentoContext.TiposDocumentoCentros
            .Where(tc => centroIds.Contains(tc.CentroId))
            .Select(tc => new { tc.TipoDocumentoId, tc.CentroId, tc.Incluido, tc.PeriodicidadEspecialMeses })
            .ToListAsync(cancellationToken);

        var deEmpresa = await documentosContext.Documentos.Operativos()
            .Where(d => d.EmpresaId != null && empresaIds.Contains(d.EmpresaId.Value))
            .Select(d => new DocumentoLeido(d.Id, d.EmpresaId!.Value, d.TipoDocumentoId, d.EstadoVigencia, d.FechaVencimiento, d.ArchivoUrl, d.EsRenuncia, d.FechaEmision))
            .ToListAsync(cancellationToken);

        List<DocumentoLeido> deTrabajador = trabajadorIds.Count == 0 ? [] : await documentosContext.Documentos.Operativos()
            .Where(d => d.TrabajadorId != null && trabajadorIds.Contains(d.TrabajadorId.Value))
            .Select(d => new DocumentoLeido(d.Id, d.TrabajadorId!.Value, d.TipoDocumentoId, d.EstadoVigencia, d.FechaVencimiento, d.ArchivoUrl, d.EsRenuncia, d.FechaEmision))
            .ToListAsync(cancellationToken);

        return new DocumentacionExigidaEnVisita(
            tipos,
            delCentro.ToDictionary(tc => (tc.TipoDocumentoId, tc.CentroId), tc => tc.Incluido),
            delCentro.ToDictionary(tc => (tc.TipoDocumentoId, tc.CentroId), tc => tc.PeriodicidadEspecialMeses),
            deEmpresa.ToLookup(d => d.PropietarioId), deTrabajador.ToLookup(d => d.PropietarioId), hoy, parametros);
    }

    public SeccionDocumentacionDto DeEmpresa(CentroDeLaVisita centro, DateOnly fechaFin) =>
        ConstruirSeccion(_porEmpresa[centro.EmpresaId], Aplicables(centro, contratacion: null), trabajadorId: null, fechaFin);

    /// <summary>
    /// Lo que se exige de serie a cada Trabajador depende de su tipo de contratación (serie documental, decisión
    /// 2026-10-16): lo que se muestra es lo mismo para todos, y solo cambia qué se echa en falta.
    /// </summary>
    public SeccionDocumentacionDto DeTrabajador(CentroDeLaVisita centro, Guid trabajadorId, TipoContratacion contratacion, DateOnly fechaFin) =>
        ConstruirSeccion(_porTrabajador[trabajadorId], Aplicables(centro, contratacion), trabajadorId, fechaFin);

    /// <summary>
    /// La marca de documentación completa hoy exige que todas las secciones estén en estado Vigente.
    /// Lo confirmado como que no caduca no aparece en la sección.
    /// </summary>
    public static bool EnRegla(SeccionDocumentacionDto seccion) => seccion.PeorEstado == EstadoDocumento.Vigente;

    /// <summary>
    /// En el listado, su panel y Visita 360, un Trabajador está listo si tiene la documentación al día y
    /// los requisitos del Centro quedan cubiertos hasta el último día de la Visita, incluido.
    /// «Por vencer» cuenta si llega a ese día. «Sin confirmar» queda pendiente.
    /// <see cref="EstadoDocumento.EnTolerancia"/> cuenta, pero esta sección todavía no lee la tolerancia del Centro: un vencido
    /// dentro de ella llega aquí como vencido y no está listo.
    /// </summary>
    public static bool EstaListo(SeccionDocumentacionDto seccion) =>
        seccion.Documentos.Count == 0
            ? EnRegla(seccion)
            : seccion.Documentos.All(d => d.Cobertura == CoberturaDeVisita.Cubierto
                && (CumplimientoDocumental.EsConforme(d.Estado) || d.Estado == EstadoDocumento.EnTolerancia));

    /// <summary>
    /// El Documento vale hoy, pero en este Centro su Tipo deja de estar cubierto antes de que acabe la Visita. Su estado
    /// general no lo dice («Vigente»), así que quien cuenta como pendiente a su Trabajador tiene que señalarlo.
    /// </summary>
    public static bool NoLlegaAlFinal(DocumentoVisitaItemDto documento) =>
        documento.Cobertura == CoberturaDeVisita.VenceAntes && CumplimientoDocumental.EsConforme(documento.Estado);

    /// <summary>
    /// Qué Tipos entran en absoluto, incluidos los que ya tienen Documento y no solo los obligatorios: todos, salvo los que el
    /// Centro excluye (<c>Incluido = false</c>). Más permisivo a propósito que <see cref="ResolucionTipoDocumentoCentro"/>: un
    /// Documento de un Tipo no obligatorio sigue siendo información relevante para la Visita.
    /// </summary>
    private bool EnAlcanceDelCentro(Guid tipoDocumentoId, Guid centroId) =>
        !_incluidos.TryGetValue((tipoDocumentoId, centroId), out var incluido) || incluido;

    private IReadOnlyDictionary<Guid, TipoAplicable> Aplicables(CentroDeLaVisita centro, TipoContratacion? contratacion)
    {
        if (_aplicables.TryGetValue((centro, contratacion), out var yaResueltos))
            return yaResueltos;

        var ambito = contratacion is null ? AmbitoAplicacion.Empresa : AmbitoAplicacion.Trabajador;
        return _aplicables[(centro, contratacion)] = _tipos
            .Where(t => t.AmbitoAplicacion == ambito && EnAlcanceDelCentro(t.Id, centro.Id))
            .Select(t => new TipoAplicable(
                t.Id, t.Nombre,
                centro.RequiereGestionCae && (contratacion is { } delTrabajador
                    ? ResolucionTipoDocumentoCentro.Aplica(_incluidos, t.Id, centro.Id, t.CuentaParaCumplimiento, t.TiposContratacionDeSerie, delTrabajador)
                    : ResolucionTipoDocumentoCentro.Aplica(_incluidos, t.Id, centro.Id, t.CuentaParaCumplimiento)),
                _periodicidades.GetValueOrDefault((t.Id, centro.Id)),
                t.Archivado, t.Mensual ? _parametros.ToleranciaMensualDias : null))
            .ToDictionary(t => t.Id);
    }

    /// <summary>Basta un Documento que cubra; si ninguno cubre, uno sin confirmar podría hacerlo. Una renuncia no cubre.</summary>
    private static (CoberturaDeVisita Cobertura, DateOnly? Vence) CoberturaDe(
        TipoAplicable tipo, IEnumerable<DocumentoLeido> delTipo, DateOnly fechaFin)
    {
        // Un Tipo archivado no admite altas: pedirlo sería pedir algo que no se puede cumplir.
        if (!tipo.Requerido || tipo.Archivado)
            return (CoberturaDeVisita.Cubierto, null);

        var coberturas = delTipo.Where(d => !d.EsRenuncia).Select(d =>
        {
            var vigencia = VigenciaDocumento.Rehidratar(d.EstadoVigencia, d.FechaVencimiento);
            if (ReglaBloqueoDeAcceso.VencimientoEfectivo(new DocumentoParaAcceso(vigencia, d.FechaEmision), tipo.PeriodicidadEspecialMeses) is { } vence)
                return (Cobertura: fechaFin.DayNumber - vence.DayNumber <= (tipo.ToleranciaMensualDias ?? 0) ? CoberturaDeVisita.Cubierto : CoberturaDeVisita.VenceAntes, Vence: (DateOnly?)vence);
            return (vigencia.Estado == EstadoVigenciaDocumento.NoCaduca ? CoberturaDeVisita.Cubierto : CoberturaDeVisita.SinConfirmar, null);
        }).ToList();

        if (coberturas.Count == 0)
            return (CoberturaDeVisita.Falta, null);
        if (coberturas.Any(c => c.Cobertura == CoberturaDeVisita.Cubierto))
            return (CoberturaDeVisita.Cubierto, null);
        return coberturas.Any(c => c.Cobertura == CoberturaDeVisita.SinConfirmar)
            ? (CoberturaDeVisita.SinConfirmar, null)
            : (CoberturaDeVisita.VenceAntes, coberturas.Max(c => c.Vence));
    }

    private SeccionDocumentacionDto ConstruirSeccion(
        IEnumerable<DocumentoLeido> documentosDelPropietario, IReadOnlyDictionary<Guid, TipoAplicable> tipos, Guid? trabajadorId, DateOnly fechaFin)
    {
        if (tipos.Count == 0)
            return new SeccionDocumentacionDto(EstadoDocumento.Vigente, []);

        var documentos = documentosDelPropietario.Where(d => tipos.ContainsKey(d.TipoDocumentoId)).ToList();

        // Una renuncia (Documento.EsRenuncia, decisión del 2026-10-17) nunca es conforme ni sustituye al apto: no cubre el
        // requisito (criterio de la evaluación de acceso del Centro y de PlanAltaVisita, que dispara la Gestión), pero el
        // Gestor CAE la sigue viendo, con su documento, para decidir.
        var tipoIdsConDocumento = documentos.Where(d => !d.EsRenuncia).Select(d => d.TipoDocumentoId).ToHashSet();

        var documentosPorTipo = documentos.ToLookup(d => d.TipoDocumentoId);
        var coberturas = tipos.Values.ToDictionary(t => t.Id, t => CoberturaDe(t, documentosPorTipo[t.Id], fechaFin));

        var items = new List<DocumentoVisitaItemDto>();

        foreach (var documento in documentos)
        {
            var estado = CalculadoraEstadoDocumento.Calcular(
                documento.EstadoVigencia, documento.FechaVencimiento, _hoy, _parametros.UmbralAmbarDias, _parametros.UmbralRojoDias,
                tipos[documento.TipoDocumentoId].ToleranciaMensualDias);
            // Una renuncia en un Tipo exigido que ningún otro Documento cubre cuenta como requisito sin cubrir.
            if (documento.EsRenuncia && tipos[documento.TipoDocumentoId].Requerido && !tipoIdsConDocumento.Contains(documento.TipoDocumentoId))
                estado = EstadoDocumento.Faltante;
            // Solo se omite lo confirmado como que no caduca; lo sin confirmar se lista.
            if (estado == EstadoDocumento.SinCaducidad) continue;

            items.Add(new DocumentoVisitaItemDto(
                documento.Id, trabajadorId, documento.TipoDocumentoId, tipos[documento.TipoDocumentoId].Nombre,
                estado, documento.FechaVencimiento, documento.ArchivoUrl,
                coberturas[documento.TipoDocumentoId].Cobertura, coberturas[documento.TipoDocumentoId].Vence));
        }

        foreach (var tipo in tipos.Values)
        {
            // La renuncia ya salió arriba como «Faltante», con su Documento: no se duplica con el marcador sin Documento.
            if (!tipo.Requerido || documentosPorTipo.Contains(tipo.Id)) continue;

            items.Add(new DocumentoVisitaItemDto(null, trabajadorId, tipo.Id, tipo.Nombre, EstadoDocumento.Faltante, null, null, coberturas[tipo.Id].Cobertura));
        }

        var ordenados = items.OrderBy(i => SeveridadEstadoDocumento.Rango(i.Estado)).ThenBy(i => i.TipoDocumentoNombre).ToList();
        var peorEstado = ordenados.Count > 0 ? ordenados[0].Estado : EstadoDocumento.Vigente;

        // Aviso independiente del estado y del sello D-4. También cuenta «No caduca», oculto en la lista.
        var sinArchivo = tipos.Values.Where(t =>
        {
            if (!t.Requerido || t.Archivado || coberturas[t.Id].Cobertura == CoberturaDeVisita.Falta) return false;
            var conArchivo = documentosPorTipo[t.Id].Where(d => !string.IsNullOrWhiteSpace(d.ArchivoUrl));
            var disponible = CoberturaDe(t, conArchivo, fechaFin).Cobertura;
            // Una copia ya vencida no puede viajar en lugar de la que aún sirve hoy.
            if (disponible == CoberturaDeVisita.VenceAntes && CoberturaDe(t, conArchivo, _hoy).Cobertura == CoberturaDeVisita.VenceAntes)
                return CoberturaDe(t, documentosPorTipo[t.Id], _hoy).Cobertura != CoberturaDeVisita.VenceAntes;
            return disponible == CoberturaDeVisita.Falta ||
                (coberturas[t.Id].Cobertura == CoberturaDeVisita.Cubierto && disponible != CoberturaDeVisita.Cubierto);
        }).Select(t => t.Nombre).Order().ToList();
        return new SeccionDocumentacionDto(peorEstado, ordenados) { TiposSinArchivo = sinArchivo };
    }
}
