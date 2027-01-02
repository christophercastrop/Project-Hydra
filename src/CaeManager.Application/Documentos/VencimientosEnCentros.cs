using CaeManager.Application.Asignaciones;
using CaeManager.Application.Centros;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Documentos;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Documentos;

/// <summary>Un Centro de Trabajo en el que un Documento vence antes que su propia fecha, y cuándo.</summary>
/// <param name="ClienteEmpresarialId">La Empresa titular del Centro (<c>Centro.ClienteId</c>), el Cliente empresarial que pide ese plazo.</param>
public record CentroConPlazo(Guid CentroId, string CentroNombre, DateOnly Fecha, Guid ClienteEmpresarialId);

/// <summary>
/// Un Documento al que algún Centro de Trabajo visible le adelanta el vencimiento. <paramref name="Centros"/> nunca está vacía y
/// va por fecha, nombre e Id.
/// </summary>
/// <param name="FechaDelDocumento">El vencimiento propio del Documento; <c>null</c> si está sin confirmar.</param>
public record VencimientoAdelantado(DateOnly? FechaDelDocumento, IReadOnlyList<CentroConPlazo> Centros)
{
    /// <summary>La fecha más temprana: la que manda cuando el Documento sale una sola vez.</summary>
    public DateOnly Fecha => Centros[0].Fecha;

    /// <summary>El Documento es de Empresa y no de Trabajador, para quien los cuenta aparte.</summary>
    public bool EsDeEmpresa { get; init; }
    public Guid TipoDocumentoId { get; init; }

    /// <summary>La vigencia y la emisión con las que se calculó, para que una reclamación note si el Documento se corrige después.</summary>
    public EstadoVigenciaDocumento EstadoDeVigencia { get; init; }

    public DateOnly FechaDeEmision { get; init; }
}

/// <summary>
/// Los vencimientos que la periodicidad de un Centro de Trabajo adelanta, para que los avisos usen la misma fecha que el acceso.
/// La fecha la decide <see cref="ReglaBloqueoDeAcceso.VencimientoEfectivo"/>, siempre en memoria: aquí solo se eligen los pares
/// (Documento, Centro) que hay que preguntarle.
///
/// <para>
/// Cuenta todo requisito incluido con periodicidad, bloquee o no el acceso, de un Tipo sin archivar y en un Centro visible con
/// gestión CAE. Un Documento de Trabajador se mira en los Centros donde el Trabajador tiene una Asignación activa; uno de
/// Empresa, en los Centros de esa Empresa y en los que tienen asignado a alguno de sus Trabajadores. Una renuncia y un Documento
/// que no caduca no se adelantan. Los avisos sin adelanto (los de la fecha propia) los sigue leyendo cada pantalla.
/// </para>
/// </summary>
public static class VencimientosEnCentros
{
    // Con más periodicidades distintas que estas, una sola rama con la cota más amplia: la consulta no crece sin límite.
    private const int MaximoDeRamasPorPeriodicidad = 6;

    private static readonly Dictionary<Guid, VencimientoAdelantado> Ninguno = [];

    /// <param name="documentosDeTrabajador">
    /// Los Documentos de Trabajador del aviso, ya con su alcance y sus exclusiones y SIN filtrar por fecha (la propia no es la que
    /// se busca); <c>null</c> si el aviso no los mira.
    /// </param>
    /// <param name="documentosDeEmpresa">Lo mismo para los de Empresa.</param>
    /// <param name="centroIdsVisibles"><c>null</c>, sin restricción; una lista vacía es ningún Centro, y entonces nada se adelanta.</param>
    /// <param name="desde">Primer día que interesa; <c>null</c> para no poner cota inferior (lo ya vencido también avisa).</param>
    /// <returns>Por Documento, solo los Centros cuya fecha cae entre <paramref name="desde"/> y <paramref name="hasta"/>.</returns>
    public static async Task<IReadOnlyDictionary<Guid, VencimientoAdelantado>> LeerAdelantadosAsync(
        IQueryable<Documento>? documentosDeTrabajador, IQueryable<Documento>? documentosDeEmpresa,
        ITiposDocumentoQueryContext tiposContext, IAsignacionesQueryContext asignacionesContext,
        ICentrosQueryContext centrosContext, ITrabajadoresQueryContext trabajadoresContext,
        IReadOnlyList<Guid>? centroIdsVisibles, DateOnly? desde, DateOnly hasta, CancellationToken cancellationToken)
    {
        if (centroIdsVisibles is { Count: 0 })
            return Ninguno;

        var requisitos = await (
            from tc in tiposContext.TiposDocumentoCentros
            where tc.Incluido && tc.PeriodicidadEspecialMeses != null
            where centroIdsVisibles == null || centroIdsVisibles.Contains(tc.CentroId)
            join tipo in tiposContext.TiposDocumento on tc.TipoDocumentoId equals tipo.Id
            where !tipo.Archivado
            join centro in centrosContext.Centros on tc.CentroId equals centro.Id
            select new { tc.TipoDocumentoId, tc.CentroId, CentroNombre = centro.Nombre, ClienteEmpresarialId = centro.ClienteId, Meses = tc.PeriodicidadEspecialMeses!.Value })
            .ToListAsync(cancellationToken);
        if (requisitos.Count == 0)
            return Ninguno;

        var sinGestionCae = await CentrosSinGestionCae.FiltrarAsync(
            centrosContext, requisitos.Select(r => r.CentroId), cancellationToken);
        requisitos = requisitos.Where(r => !sinGestionCae.Contains(r.CentroId)).ToList();
        if (requisitos.Count == 0)
            return Ninguno;

        var tipoIds = requisitos.Select(r => r.TipoDocumentoId).Distinct().ToList();
        var centroIds = requisitos.Select(r => r.CentroId).Distinct().ToList();
        var filasConPeriodicidad = tiposContext.TiposDocumentoCentros.Where(tc => tc.Incluido
            && tc.PeriodicidadEspecialMeses != null && tipoIds.Contains(tc.TipoDocumentoId) && centroIds.Contains(tc.CentroId));

        IQueryable<ParDocumentoCentro>? pares = null;
        foreach (var (meses, primeraEmision, ultimaEmision) in Ramas(requisitos.Select(r => r.Meses), desde, hasta))
        {
            var filas = meses is { } exactos
                ? filasConPeriodicidad.Where(tc => tc.PeriodicidadEspecialMeses == exactos)
                : filasConPeriodicidad;

            if (documentosDeTrabajador is not null)
            {
                var deTrabajador = Pares(
                    ConEmisionEntre(documentosDeTrabajador, primeraEmision, ultimaEmision), filas)
                    .Where(p => p.TrabajadorId != null && asignacionesContext.Asignaciones.Any(a =>
                        a.FechaBaja == null && a.CentroId == p.CentroId && a.TrabajadorId == p.TrabajadorId));
                pares = pares is null ? deTrabajador : pares.Concat(deTrabajador);
            }

            if (documentosDeEmpresa is not null)
            {
                // La Empresa del Trabajador, sea cual sea la columna que la guarda (como EvaluacionDeAccesoPorCentroService).
                var deEmpresa = Pares(
                    ConEmisionEntre(documentosDeEmpresa, primeraEmision, ultimaEmision), filas)
                    .Where(p => p.EmpresaId != null && (
                        centrosContext.Centros.Any(c => c.Id == p.CentroId && c.EmpresaId == p.EmpresaId)
                        || asignacionesContext.Asignaciones.Any(a => a.FechaBaja == null && a.CentroId == p.CentroId
                            && trabajadoresContext.Trabajadores.Any(t =>
                                t.Id == a.TrabajadorId && (t.EmpresaId ?? t.SubcontrataId) == p.EmpresaId))));
                pares = pares is null ? deEmpresa : pares.Concat(deEmpresa);
            }
        }

        if (pares is null)
            return Ninguno;

        var centros = requisitos.GroupBy(r => r.CentroId).ToDictionary(g => g.Key, g => g.First());
        return (await pares.ToListAsync(cancellationToken))
            .Select(p => (Par: p, Fecha: ReglaBloqueoDeAcceso.VencimientoEfectivo(
                new DocumentoParaAcceso(VigenciaDocumento.Rehidratar(p.EstadoVigencia, p.FechaVencimiento), p.FechaEmision), p.Meses)))
            // La regla nunca da una fecha posterior a la propia: si es otra, el Centro la adelanta (o le pone la que no tenía).
            .Where(p => p.Fecha is { } fecha && fecha <= hasta && (desde is null || fecha >= desde)
                && fecha != p.Par.FechaVencimiento)
            .GroupBy(p => p.Par.DocumentoId)
            .ToDictionary(g => g.Key, g => new VencimientoAdelantado(
                g.First().Par.FechaVencimiento,
                g.Select(p => new CentroConPlazo(
                        p.Par.CentroId, centros[p.Par.CentroId].CentroNombre, p.Fecha!.Value, centros[p.Par.CentroId].ClienteEmpresarialId))
                    .OrderBy(c => c.Fecha).ThenBy(c => c.CentroNombre, StringComparer.Ordinal).ThenBy(c => c.CentroId)
                    .ToList())
            {
                TipoDocumentoId = g.First().Par.TipoDocumentoId,
                EsDeEmpresa = g.First().Par.TrabajadorId is null,
                EstadoDeVigencia = g.First().Par.EstadoVigencia,
                FechaDeEmision = g.First().Par.FechaEmision
            });
    }

    /// <summary>
    /// Las fechas en las que un Documento vence dentro de un rango, para las vistas por día: la propia (sin adelanto) y una por cada
    /// fecha en la que vence en algún Centro, con los Centros de ese día. Un mismo Documento puede salir varios días.
    /// </summary>
    public static IEnumerable<(DateOnly Fecha, VencimientoAdelantado? Adelanto)> Hitos(
        DateOnly? fechaDelDocumento, VencimientoAdelantado? adelanto, DateOnly desde, DateOnly hasta)
    {
        if (fechaDelDocumento is { } propia && propia >= desde && propia <= hasta)
            yield return (propia, null);

        if (adelanto is null)
            yield break;

        foreach (var dia in adelanto.Centros.Where(c => c.Fecha >= desde && c.Fecha <= hasta).GroupBy(c => c.Fecha))
            yield return (dia.Key, adelanto with { FechaDelDocumento = fechaDelDocumento, Centros = dia.ToList() });
    }

    /// <summary>
    /// La primera emisión con la que un Documento puede vencer desde <paramref name="desde"/> en un Centro que pide renovarlo a los
    /// <paramref name="meses"/>. Solo es una cota: cuenta por meses de calendario enteros, así que nunca deja fuera un vencimiento de
    /// verdad (sumar meses recorta el día a fin de mes, y deshacerlo exacto no es posible), aunque traiga alguno de más.
    /// </summary>
    public static DateOnly PrimeraEmision(int meses, DateOnly desde)
    {
        var mes = IndiceDeMes(desde) - meses;
        return mes < IndiceDeMes(DateOnly.MinValue) ? DateOnly.MinValue : new DateOnly((int)(mes / 12), (int)(mes % 12) + 1, 1);
    }

    /// <summary>
    /// La última emisión con la que un Documento puede vencer hasta <paramref name="hasta"/>, con la misma cota por meses enteros que
    /// <see cref="PrimeraEmision"/>; <c>null</c> si ninguna puede. Con el último día representable no hay cota: ahí satura la regla.
    /// </summary>
    public static DateOnly? UltimaEmision(int meses, DateOnly hasta)
    {
        if (hasta == DateOnly.MaxValue)
            return DateOnly.MaxValue;

        var mes = IndiceDeMes(hasta) - meses;
        if (mes < IndiceDeMes(DateOnly.MinValue))
            return null;

        var (anio, mesDelAnio) = ((int)(mes / 12), (int)(mes % 12) + 1);
        return new DateOnly(anio, mesDelAnio, DateTime.DaysInMonth(anio, mesDelAnio));
    }

    private static long IndiceDeMes(DateOnly fecha) => fecha.Year * 12L + fecha.Month - 1;

    // Una rama por periodicidad distinta, con su cota de emisión; null en Meses es «cualquiera», con la cota más amplia de todas.
    private static IEnumerable<(int? Meses, DateOnly? PrimeraEmision, DateOnly UltimaEmision)> Ramas(
        IEnumerable<int> periodicidades, DateOnly? desde, DateOnly hasta)
    {
        // La última emisión decrece con los meses: quien no cabe hoy no cabe con más.
        var ramas = periodicidades.Distinct().Order()
            .Select(meses => (
                Meses: (int?)meses,
                PrimeraEmision: desde is { } primerDia ? PrimeraEmision(meses, primerDia) : (DateOnly?)null,
                UltimaEmision: UltimaEmision(meses, hasta)))
            .Where(r => r.UltimaEmision is not null)
            .Select(r => (r.Meses, r.PrimeraEmision, UltimaEmision: r.UltimaEmision!.Value))
            .ToList();

        return ramas.Count <= MaximoDeRamasPorPeriodicidad
            ? ramas
            : [(null, ramas[^1].PrimeraEmision, ramas[0].UltimaEmision)];
    }

    private static IQueryable<Documento> ConEmisionEntre(IQueryable<Documento> documentos, DateOnly? primera, DateOnly ultima)
    {
        documentos = documentos.Where(d => d.FechaEmision <= ultima);
        return primera is { } desde ? documentos.Where(d => d.FechaEmision >= desde) : documentos;
    }

    private static IQueryable<ParDocumentoCentro> Pares(IQueryable<Documento> documentos, IQueryable<TipoDocumentoCentro> filas) =>
        from d in documentos
        where !d.EsRenuncia && d.EstadoVigencia != EstadoVigenciaDocumento.NoCaduca
        join tc in filas on d.TipoDocumentoId equals tc.TipoDocumentoId
        select new ParDocumentoCentro
        {
            DocumentoId = d.Id,
            TipoDocumentoId = d.TipoDocumentoId,
            TrabajadorId = d.TrabajadorId,
            EmpresaId = d.EmpresaId,
            CentroId = tc.CentroId,
            Meses = tc.PeriodicidadEspecialMeses,
            EstadoVigencia = d.EstadoVigencia,
            FechaVencimiento = d.FechaVencimiento,
            FechaEmision = d.FechaEmision
        };

    private sealed class ParDocumentoCentro
    {
        public Guid DocumentoId { get; init; }
        public Guid TipoDocumentoId { get; init; }
        public Guid? TrabajadorId { get; init; }
        public Guid? EmpresaId { get; init; }
        public Guid CentroId { get; init; }
        public int? Meses { get; init; }
        public EstadoVigenciaDocumento EstadoVigencia { get; init; }
        public DateOnly? FechaVencimiento { get; init; }
        public DateOnly FechaEmision { get; init; }
    }
}
