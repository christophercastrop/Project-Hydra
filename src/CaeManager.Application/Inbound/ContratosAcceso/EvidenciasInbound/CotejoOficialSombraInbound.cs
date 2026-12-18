using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;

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

/// <summary>El cotejo es determinista y ciego. No emite veredictos, autorizaciones ni rechazos.</summary>
public static class CotejoOficialSombraInbound
{
    // Tras la apertura autorizada y dentro de la serialización del original. El perfil del Tenant TEC
    // nunca elige un tipo en el Tenant TCE ni se toma la huella de la propia lectura como prueba del PDF.
    internal static ObservacionSombraInbound? Preparar(
        Guid tenantTceId, Guid contratoId, Guid tenantTecId, DocumentoInboundDto listado, ArchivoInboundDto archivo,
        FechasDocumentoOriginalBloqueado bloqueado, ReadOnlySpan<byte> contenido, CatalogoValidacionInbound catalogo,
        ExigenciasDelCentro exigencias, string? paisEmpresaContratista, LecturaOficialSombra? lectura,
        DateTime ahoraUtc)
    {
        if (listado.TrabajadorId is not null || listado.SoloConclusionAptitud || listado.SubidoPorQuienLee
            || listado.SubidoUtc.Kind != DateTimeKind.Utc || listado.SubidoUtc == default || listado.SubidoUtc > ahoraUtc
            || lectura?.AnalizadaEnUtc < listado.SubidoUtc
            || archivo.DocumentoId != listado.DocumentoId || archivo.SoloConclusionAptitud || contenido.IsEmpty
            || !OriginalesInbound.EsDelTenantDelContrato(archivo, tenantTecId)
            || !bloqueado.ArchivoCoincide || !bloqueado.CoincidenCon(listado)
            || catalogo.Resolver(listado) is not { SoloConclusionAptitud: false } tipo
            || exigencias.Tipo(tipo.Id) is not { } vigente
            || !string.Equals(vigente.Nombre.Trim(), listado.TipoDocumentoNombre.Trim(), StringComparison.OrdinalIgnoreCase)
            || vigente.PerfilDocumentoOficial == PerfilDocumentoOficial.Ninguno)
            return null;

        var original = new VeredictoInbound.Objeto(contratoId, tenantTecId, listado.DocumentoId,
            Convert.ToHexStringLower(SHA256.HashData(contenido)), tipo.Id, bloqueado.FechaEmision, bloqueado.FechaVencimiento);
        var resultado = ParaEmpresa(tenantTceId, original, exigencias, paisEmpresaContratista,
            lectura, ahoraUtc);
        if (resultado is not { } fila)
            return null;

        var motivo = fila.Motivo;
        if (motivo == MotivoCotejoSombra.Coincidencia && (listado.EstadoVigencia, listado.FechaVencimiento)
            is not ((EstadoVigenciaDocumento.NoCaduca, null) or (EstadoVigenciaDocumento.VenceEnFecha, not null)))
            motivo = MotivoCotejoSombra.CriteriosPendientes;
        return ObservacionSombraInbound.Crear(original, fila.Observacion.Metodo,
            motivo == MotivoCotejoSombra.Coincidencia ? PropuestaValidacionInbound.Validar : PropuestaValidacionInbound.Abstenerse,
            motivo, ocultaAlGestorCae: true);
    }

    private static (TipoDocumento Tipo, RequisitoEfectivo Pedido)? ExigenciaOficial(
        Guid tenantTceId, VeredictoInbound.Objeto original, ExigenciasDelCentro exigencias, string? paisEmpresaContratista)
    {
        var tipo = exigencias.Tipo(original.TipoDocumentoId);
        if (tipo is null || tipo.Id != original.TipoDocumentoId || tipo.TenantId != tenantTceId || tipo.Archivado
            || tipo.AmbitoAplicacion != AmbitoAplicacion.Empresa || tipo.RevelaSalud || tipo.SoloConclusionAptitud)
            return null;

        var pedido = exigencias.Pedidos(original.ContratoAccesoId, paisEmpresaContratista, EntidadRequisito.Empresa, null)
            .SingleOrDefault(r => r.TipoDocumentoId == tipo.Id);
        if (pedido is null || pedido.Niveles.Any(n => !n.TiposQueLoCubren.Contains(tipo.Id)
            || n.Requisito is { } r && (!r.Activo || r.TenantId != tenantTceId || r.TipoDocumentoId != tipo.Id)
            || n.TiposQueLoCubren.Any(id => exigencias.Tipo(id) is not { RevelaSalud: false, Archivado: false } t
                || t.TenantId != tenantTceId)))
            return null;

        return (tipo, pedido);
    }

    internal static string? CriterioAlDecidir(Guid tenantTceId, VeredictoInbound.Objeto original,
        ExigenciasDelCentro exigencias, string? paisEmpresaContratista, DateTime ahoraUtc)
    {
        if (ExigenciaOficial(tenantTceId, original, exigencias, paisEmpresaContratista) is not { } exigencia
            || exigencia.Tipo.PerfilDocumentoOficial == PerfilDocumentoOficial.Ninguno)
            return null;
        var (tipo, pedido) = exigencia;
        return Clave(tipo.PerfilDocumentoOficial, PeriodoExigido(tipo.PerfilDocumentoOficial, pedido, DiaDeNegocio.De(ahoraUtc)),
            Version(tipo, pedido));
    }

    internal static (ObservacionValidacionInbound Observacion, MotivoCotejoSombra Motivo)? ParaEmpresa(
        Guid tenantTceId, VeredictoInbound.Objeto original, ExigenciasDelCentro exigencias, string? paisEmpresaContratista,
        LecturaOficialSombra? lectura, DateTime ahoraUtc)
    {
        if (ExigenciaOficial(tenantTceId, original, exigencias, paisEmpresaContratista) is not { } exigencia)
            return null;
        var (tipo, pedido) = exigencia;
        var hoy = DiaDeNegocio.De(ahoraUtc);
        var acreditados = string.IsNullOrWhiteSpace(tipo.CriteriosValidacion)
            && tipo.DatosAdicionales == DatosAdicionalesDocumento.Ninguno
            && pedido.Niveles.All(n => n.Requisito is { Criterio: null, AmbitoDocumento: AmbitoDocumentoRequisito.GeneralTec }
                && (n.Requisito.PerfilLiquidacionSombra is null || n.Requisito.PerfilLiquidacionSombra == tipo.PerfilDocumentoOficial)
                && n.Vigencias.Count > 0 && original.FechaEmision <= hoy
                && ValoradorRequisitoInbound.ValorarVigencias(n.Vigencias, 0, original.FechaEmision,
                    original.FechaVencimiento, hoy).Estado == EstadoAptitudInbound.Apto);
        return Comparar(tenantTceId, original, tipo.PerfilDocumentoOficial, lectura, ahoraUtc,
            Version(tipo, pedido), acreditados, PeriodoExigido(tipo.PerfilDocumentoOficial, pedido, hoy));
    }

    // El periodo procede exclusivamente de las capas efectivas del Tenant TCE. Ni la lectura del PDF ni
    // la fecha declarada por el Tenant TEC pueden elegir el mes contra el que se comprueba el original.
    private static DateOnly? PeriodoExigido(PerfilDocumentoOficial perfil, RequisitoEfectivo pedido, DateOnly hoy)
    {
        if (perfil is not (PerfilDocumentoOficial.Rnt or PerfilDocumentoOficial.Rlc))
            return null;

        if (pedido.Niveles.Any(n => n.Requisito?.PerfilLiquidacionSombra != perfil))
            return null;
        var meses = pedido.Niveles.Select(n => n.Requisito?.MesesAtrasLiquidacionSombra).Distinct().ToArray();
        return meses is [int desfase] && desfase >= 0 && desfase < (hoy.Year - 1) * 12 + hoy.Month
            ? new DateOnly(hoy.Year, hoy.Month, 1).AddMonths(-desfase)
            : null;
    }

    // Dos capas idénticas y el orden de las filas no cambian la regla. Solo se conserva la huella.
    private static string Version(TipoDocumento tipo, RequisitoEfectivo pedido)
    {
        var niveles = pedido.Niveles.Select(n => JsonSerializer.Serialize(new
        {
            n.Capa,
            n.NivelOrigen,
            n.BloqueaAcceso,
            n.BloqueaPago,
            n.ToleranciaDias,
            Vigencias = n.Vigencias.Distinct().OrderBy(v => v.Modo).ThenBy(v => v.Meses),
            Tipos = n.TiposQueLoCubren.Order(),
            Plantilla = n.Requisito is { } r ? new
            {
                r.Origen,
                r.BaseNormativa,
                r.ReferenciaNormativa,
                r.Criterio,
                r.AmbitoDocumento,
                r.SePideA,
                r.TiposContratacion,
                Equivalencias = r.Equivalencias.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal),
            } : null,
        }) + (n.Requisito?.MesesAtrasLiquidacionSombra is { } meses
            ? FormattableString.Invariant($"/{n.Requisito.PerfilLiquidacionSombra}/{meses}") : string.Empty))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            tipo.PerfilDocumentoOficial,
            tipo.CriteriosValidacion,
            tipo.DatosAdicionales,
            tipo.Sensibilidad,
            tipo.VigenciaMeses,
            tipo.AplicaVencimientoAutomatico,
            Niveles = niveles,
        })));
    }

    private static string Clave(PerfilDocumentoOficial perfil, DateOnly? periodo, string version)
    {
        var mes = perfil is PerfilDocumentoOficial.Rnt or PerfilDocumentoOficial.Rlc
            ? periodo?.ToString("yyyy-MM", CultureInfo.InvariantCulture) ?? "sin-mes" : "na";
        return $"{perfil}/{mes}/{version}";
    }

    internal static (ObservacionValidacionInbound Observacion, MotivoCotejoSombra Motivo) Comparar(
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
        // El sello de órgano no identifica por sí solo al emisor. Medimos esa hipótesis experimental
        // a ciegas y separada de cualquier contraste real del código con el organismo.
        var metodo = lectura?.Confianza == NivelConfianzaDocumental.VerificadoOficialmente
            ? "emisor-confirmado-2" : "experimental-sello-2";
        return (new(tenantTceId, original, new($"{metodo}/{Clave(perfilExigido, periodoExigido, versionCriterios)}"),
            ahoraUtc, propuesta, OcultaAlGestorCae: true)
        { Motivo = motivo }, motivo);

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
