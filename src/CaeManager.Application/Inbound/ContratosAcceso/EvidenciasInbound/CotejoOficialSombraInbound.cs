using System.Globalization;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.EvidenciasInbound;

namespace CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;

/// <summary>Señales del análisis previo del Tenant TEC. No contienen el CIF, el código de verificación ni el PDF.</summary>
public sealed record LecturaOficialSombra(
    Guid TenantTecId, Guid DocumentoId, string HuellaSha256, PerfilDocumentoOficial Perfil,
    DateTime AnalizadaEnUtc, NivelConfianzaDocumental Confianza, ResultadoCotejoDocumentoOficial Cotejo,
    DateOnly? Emision, string? Periodo)
{
    public static LecturaOficialSombra? Desde(VerificacionDocumentoOficial analisis)
    {
        if (analisis.TenantId == Guid.Empty || !EvidenciaInbound.EsHuellaSha256(analisis.HuellaOriginalSha256)
            || analisis.Decision != DecisionValidacionOficial.RevisionRequerida)
            return null;

        return new(analisis.TenantId, analisis.DocumentoId, analisis.HuellaOriginalSha256!, analisis.Perfil,
            analisis.CreadaEnUtc, analisis.NivelConfianza, analisis.ResultadoCotejo,
            analisis.FechaEmisionDetectada, analisis.PeriodoDetectado);
    }
}

public enum MotivoCotejoSombra
{
    SinLectura, OtroOriginal, AnalisisPosterior, PerfilNoCompatible, FirmaInsuficiente, DatosSinConfirmar,
    FechaNoCoincidente, FueraDeVigencia, PeriodoNoCoincidente, CriteriosPendientes, Coincidencia
}

/// <summary>El cotejo es determinista y ciego. No emite veredictos, autorizaciones ni rechazos.</summary>
public static class CotejoOficialSombraInbound
{
    public static (ObservacionValidacionInbound Observacion, MotivoCotejoSombra Motivo) Comparar(
        Guid tenantTceId, VeredictoInbound.Objeto original, PerfilDocumentoOficial perfilExigido,
        LecturaOficialSombra? lectura, DateTime ahoraUtc,
        string versionCriterios, bool demasCriteriosAcreditados, DateOnly? periodoExigido = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(versionCriterios);
        if (tenantTceId == Guid.Empty || original.TenantOrigenId == Guid.Empty || tenantTceId == original.TenantOrigenId
            || original.DocumentoOrigenId == Guid.Empty || original.TipoDocumentoId == Guid.Empty
            || original.ContratoAccesoId == Guid.Empty || !EvidenciaInbound.EsHuellaSha256(original.HuellaOriginalSha256))
            throw new ArgumentException("Falta la identificación del original autorizado.", nameof(original));
        if (ahoraUtc.Kind != DateTimeKind.Utc || ahoraUtc == default)
            throw new ArgumentException("La propuesta necesita el instante UTC del servidor.", nameof(ahoraUtc));

        var diaDeNegocio = DiaDeNegocio.De(ahoraUtc);
        var motivo = Evaluar();
        var propuesta = motivo == MotivoCotejoSombra.Coincidencia
            ? PropuestaValidacionInbound.Validar : PropuestaValidacionInbound.Abstenerse;
        return (new(tenantTceId, original, new($"oficial-1/{perfilExigido}/{versionCriterios}"),
            ahoraUtc, propuesta, OcultaAlGestorCae: true), motivo);

        MotivoCotejoSombra Evaluar()
        {
            if (lectura is null)
                return MotivoCotejoSombra.SinLectura;
            if (lectura.TenantTecId != original.TenantOrigenId || lectura.DocumentoId != original.DocumentoOrigenId
                || lectura.HuellaSha256 != original.HuellaOriginalSha256)
                return MotivoCotejoSombra.OtroOriginal;
            if (lectura.AnalizadaEnUtc.Kind != DateTimeKind.Utc || lectura.AnalizadaEnUtc == default
                || lectura.AnalizadaEnUtc > ahoraUtc)
                return MotivoCotejoSombra.AnalisisPosterior;
            if (lectura.Perfil != perfilExigido || perfilExigido is not (PerfilDocumentoOficial.CorrienteTgss
                or PerfilDocumentoOficial.Ita or PerfilDocumentoOficial.Rnt or PerfilDocumentoOficial.Rlc))
                return MotivoCotejoSombra.PerfilNoCompatible;
            if (lectura.Confianza is not (NivelConfianzaDocumental.FirmaValida or NivelConfianzaDocumental.VerificadoOficialmente))
                return MotivoCotejoSombra.FirmaInsuficiente;
            if (lectura.Cotejo != ResultadoCotejoDocumentoOficial.Coincide)
                return MotivoCotejoSombra.DatosSinConfirmar;
            if (lectura.Emision != original.FechaEmision)
                return MotivoCotejoSombra.FechaNoCoincidente;
            if (original.FechaEmision > diaDeNegocio || original.FechaVencimiento < diaDeNegocio)
                return MotivoCotejoSombra.FueraDeVigencia;
            if (perfilExigido is PerfilDocumentoOficial.Rlc or PerfilDocumentoOficial.Rnt
                && (periodoExigido is null || lectura.Periodo != periodoExigido.Value.ToString("yyyy-MM", CultureInfo.InvariantCulture)
                    || original.FechaEmision != new DateOnly(periodoExigido.Value.Year, periodoExigido.Value.Month, 1)))
                return MotivoCotejoSombra.PeriodoNoCoincidente;
            return demasCriteriosAcreditados ? MotivoCotejoSombra.Coincidencia : MotivoCotejoSombra.CriteriosPendientes;
        }
    }
}
