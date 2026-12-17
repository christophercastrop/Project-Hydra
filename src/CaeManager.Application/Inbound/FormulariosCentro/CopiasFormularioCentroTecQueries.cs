using System.Security.Cryptography;
using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Tenants.Encargo;
using MediatR;

namespace CaeManager.Application.Inbound.FormulariosCentro;

public sealed record CursorCopiasFormularioTec(DateTime GeneradoEnUtc, Guid GeneracionId);

[AreaDelEncargo("AutorizacionesLectura")]
public sealed record ObtenerCopiasFormularioCentroTecQuery(Guid ContratoAccesoId, Guid RequisitoId,
    Guid? TrabajadorId = null, CursorCopiasFormularioTec? AntesDe = null) : IRequest<PaginaCopiasFormularioTec?>;

public sealed record PaginaCopiasFormularioTec(IReadOnlyList<CopiaFormularioTecDto> Copias, CursorCopiasFormularioTec? Siguiente);

public sealed record CopiaFormularioTecDto(Guid GeneracionId, DateTime GeneradoEnUtc, string Idioma, int NumeroVersion,
    bool EdicionAnterior, bool ConAvisos, IReadOnlyList<Guid> Trabajadores, Guid? UltimaDevolucionId,
    int? VersionDevuelta, DateTime? SubidoEnUtc)
{
    public override string ToString() => nameof(CopiaFormularioTecDto);
}

/// <summary>Sin devolución se recupera la copia generada. Una devolución debe coincidir con la última versión.</summary>
[AreaDelEncargo("AutorizacionesLectura")]
public sealed record DescargarCopiaFormularioCentroTecQuery(Guid ContratoAccesoId, Guid RequisitoId, Guid GeneracionId,
    Guid? DevolucionId = null) : IRequest<ArchivoCopiaFormularioTec?>;

public sealed class ArchivoCopiaFormularioTec : IDisposable
{
    private readonly LecturaAlmacenadaParaAnalisis _lectura;
    internal ArchivoCopiaFormularioTec(LecturaAlmacenadaParaAnalisis lectura, bool edicionAnterior)
    {
        _lectura = lectura;
        EdicionAnterior = edicionAnterior;
    }

    public byte[] Pdf => _lectura.Contenido;
    public bool EdicionAnterior { get; }

    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(Pdf);
        _lectura.Dispose();
    }
}

public sealed class ObtenerCopiasFormularioCentroTecQueryHandler(IAutorizacionInbound autorizacion, ITenantActual tenant,
    ICurrentUserService usuario, IDevolucionesFormularioCentroTec registro)
    : IRequestHandler<ObtenerCopiasFormularioCentroTecQuery, PaginaCopiasFormularioTec?>
{
    public async Task<PaginaCopiasFormularioTec?> Handle(ObtenerCopiasFormularioCentroTecQuery request, CancellationToken ct)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.ParticipanteTec, ct)
            || !await AutorizacionLecturaAutoridad.EsAdministradorAsync(usuario)
            || tenant.TenantId is not { } tec || tec == Guid.Empty
            || await usuario.ObtenerUsuarioActualIdAsync() is not { } actor || actor == Guid.Empty
            || request.ContratoAccesoId == Guid.Empty || request.RequisitoId == Guid.Empty || request.TrabajadorId == Guid.Empty
            || request.AntesDe is { } cursor && (cursor.GeneracionId == Guid.Empty || cursor.GeneradoEnUtc.Kind != DateTimeKind.Utc)
            || !registro.AdmiteOperacionIndependiente)
            return null;

        var pagina = await registro.ListarAsync(tec, request, ct);
        return tenant.TenantId == tec && await usuario.ObtenerUsuarioActualIdAsync() == actor
            && await autorizacion.TieneAsync(CapacidadInbound.ParticipanteTec, ct)
            && await AutorizacionLecturaAutoridad.EsAdministradorAsync(usuario) ? pagina : null;
    }
}

public sealed class DescargarCopiaFormularioCentroTecQueryHandler(IAutorizacionInbound autorizacion, ITenantActual tenant,
    ICurrentUserService usuario, IDevolucionesFormularioCentroTec registro, IFileStorageService almacen,
    IPresupuestoMemoriaDocumentos memoria) : IRequestHandler<DescargarCopiaFormularioCentroTecQuery, ArchivoCopiaFormularioTec?>
{
    public async Task<ArchivoCopiaFormularioTec?> Handle(DescargarCopiaFormularioCentroTecQuery request, CancellationToken ct)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.ParticipanteTec, ct)
            || !await AutorizacionLecturaAutoridad.EsAdministradorAsync(usuario)
            || tenant.TenantId is not { } tec || tec == Guid.Empty
            || await usuario.ObtenerUsuarioActualIdAsync() is not { } actor || actor == Guid.Empty
            || request.ContratoAccesoId == Guid.Empty || request.RequisitoId == Guid.Empty
            || request.GeneracionId == Guid.Empty || request.DevolucionId == Guid.Empty || !registro.AdmiteOperacionIndependiente)
            return null;

        var inicial = await ResolverAsync();
        if (inicial is not { } origen)
            return null;

        LecturaAlmacenadaParaAnalisis? lectura = null;
        try
        {
            lectura = await LecturaAlmacenadaParaAnalisis.LeerHastaAsync(almacen, memoria, origen.Clave,
                LimitesArchivoSubido.TamanoMaximoBytes, 1, ct);
            if (Convert.ToHexStringLower(SHA256.HashData(lectura.Contenido)) != origen.Huella || await ResolverAsync() != inicial)
                return null;
            var salida = new ArchivoCopiaFormularioTec(lectura, origen.Anterior);
            lectura = null;
            return salida;
        }
        catch (Exception e) when (e is IOException or CryptographicException or ArchivoAlmacenadoDemasiadoGrandeException)
        {
            return null;
        }
        finally
        {
            if (lectura is not null)
            {
                CryptographicOperations.ZeroMemory(lectura.Contenido);
                lectura.Dispose();
            }
        }

        async Task<(string Clave, string Huella, bool Anterior)?> ResolverAsync()
        {
            var datos = await registro.ObtenerAsync(request.GeneracionId, ct);
            if (datos is null || datos.Copia.TenantId != tec || datos.Copia.Id != request.GeneracionId
                || datos.Copia.ContratoAccesoId != request.ContratoAccesoId || datos.Copia.RequisitoId != request.RequisitoId
                || tenant.TenantId != tec || await usuario.ObtenerUsuarioActualIdAsync() != actor
                || !await autorizacion.TieneAsync(CapacidadInbound.ParticipanteTec, ct)
                || !await AutorizacionLecturaAutoridad.EsAdministradorAsync(usuario))
                return null;
            var clave = datos.Copia.ArchivoUrl;
            var huella = datos.Copia.HuellaSha256;
            if (request.DevolucionId is { } id)
            {
                if (datos.Ultima is not { } ultima || ultima.Id != id || ultima.TenantId != tec
                    || ultima.GeneracionId != request.GeneracionId)
                    return null;
                clave = ultima.ArchivoUrl;
                huella = ultima.HuellaSha256;
            }
            return ClavesDeAlmacen.EsDeLaCarpetaDelTenant(clave, tec) ? (clave, huella, datos.EdicionAnterior) : null;
        }
    }
}
