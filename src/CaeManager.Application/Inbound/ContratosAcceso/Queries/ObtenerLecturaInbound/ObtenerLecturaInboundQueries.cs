using System.Security.Cryptography;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Application.Tenants.Encargo;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerLecturaInbound;

// Las lecturas Inbound comparten autoridad (LecturaInboundAutoridad) antes de llamar al lector: la cartera no
// sustituye a la función de la base, ni la función a la cartera. Null = no encontrado, sin distinguir contrato invisible,
// rol que no valida o falta de autorización aplicable del Tenant de la Empresa contratista. Para que los Documentos no
// distingan «contrato visible sin autorización» (lista vacía) de «contrato invisible» (null), su handler pregunta antes
// por la autorización y responde null si no hay una vigente hoy; una lista vacía solo dice «autorizado, sin Documentos en
// el alcance» (o una revocación entre las dos llamadas, que la base corta igual).

/// <summary>¿Hay autorización del Tenant de la Empresa contratista para este contrato?</summary>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerAutorizacionInboundQuery(Guid ContratoAccesoId) : IRequest<AutorizacionInboundDto?>;

/// <summary>
/// Los Documentos autorizados por este contrato, sin archivo. Con el Centro dado de baja, solo los ya decididos
/// (<see cref="RecepcionDelCentro"/>).
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerDocumentosInboundQuery(Guid ContratoAccesoId) : IRequest<IReadOnlyList<DocumentoInboundDto>?>;

/// <summary>
/// El contenido de un Documento original autorizado, en solo lectura (Inbound M1, PR 4): el binario y su tipo MIME, nunca la
/// referencia del almacenamiento del Tenant de la Empresa contratista. De un tipo de salud solo se abre el certificado de
/// «solo conclusión de aptitud», porque la función de la base no deja pasar ningún otro.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerArchivoInboundQuery(Guid ContratoAccesoId, Guid DocumentoId) : IRequest<ContenidoArchivoInboundDto?>;

public record ContenidoArchivoInboundDto(byte[] Contenido, string TipoMime)
{
    public string? AperturaLote { get; init; }
}

public class ObtenerAutorizacionInboundQueryHandler(
    IContratosAccesoQueryContext contratosContext, IAlcanceDatosService alcanceDatos, ICurrentUserService currentUser,
    ILectorDocumentosInbound lector, IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<ObtenerAutorizacionInboundQuery, AutorizacionInboundDto?>
{
    public async Task<AutorizacionInboundDto?> Handle(ObtenerAutorizacionInboundQuery request, CancellationToken cancellationToken) =>
        await autorizacionInbound.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken)
        && await LecturaInboundAutoridad.PuedeLeerAsync(request.ContratoAccesoId, contratosContext, alcanceDatos, currentUser, cancellationToken)
            ? await lector.AutorizacionDelContratoAsync(request.ContratoAccesoId, cancellationToken)
            : null;
}

public class ObtenerDocumentosInboundQueryHandler(
    IContratosAccesoQueryContext contratosContext, IAlcanceDatosService alcanceDatos, ICurrentUserService currentUser,
    ILectorDocumentosInbound lector, IAutorizacionInbound autorizacionInbound,
    IEvidenciasInboundQueryContext evidenciasContext, IVeredictosInboundQueryContext veredictosContext)
    : IRequestHandler<ObtenerDocumentosInboundQuery, IReadOnlyList<DocumentoInboundDto>?>
{
    public async Task<IReadOnlyList<DocumentoInboundDto>?> Handle(ObtenerDocumentosInboundQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken))
            return null;

        if (!await LecturaInboundAutoridad.PuedeLeerAsync(request.ContratoAccesoId, contratosContext, alcanceDatos, currentUser, cancellationToken))
            return null;

        var autorizacion = await lector.AutorizacionDelContratoAsync(request.ContratoAccesoId, cancellationToken);
        if (autorizacion is not { VigenteHoy: true })
            return null;

        if (await RecepcionDelCentro.AbiertaAsync(request.ContratoAccesoId, contratosContext, cancellationToken))
            return await lector.DocumentosAutorizadosAsync(request.ContratoAccesoId, cancellationToken);

        // Sin nada decidido no se llega al lector, que dejaría una traza en el Tenant de la Empresa contratista.
        var decididos = await RecepcionDelCentro.DecididosAsync(
            request.ContratoAccesoId, evidenciasContext, veredictosContext, cancellationToken);
        return decididos.Count == 0 ? []
            : [.. (await lector.DocumentosAutorizadosAsync(request.ContratoAccesoId, cancellationToken)).Where(d => decididos.Contains(d.DocumentoId))];
    }
}

public class ObtenerArchivoInboundQueryHandler(
    IContratosAccesoQueryContext contratosContext, IAlcanceDatosService alcanceDatos, ICurrentUserService currentUser,
    ILectorDocumentosInbound lector, IAlmacenOriginalesInbound almacenOriginales, IAutorizacionInbound autorizacionInbound,
    IEvidenciasInboundQueryContext evidenciasContext, IVeredictosInboundQueryContext veredictosContext)
    : IRequestHandler<ObtenerArchivoInboundQuery, ContenidoArchivoInboundDto?>
{
    public async Task<ContenidoArchivoInboundDto?> Handle(ObtenerArchivoInboundQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken))
            return null;

        return await AbrirTrasLaCapacidadAsync(
            request.ContratoAccesoId, request.DocumentoId, contratosContext, evidenciasContext, veredictosContext, alcanceDatos, currentUser,
            lector, almacenOriginales,
            cancellationToken);
    }

    /// <summary>
    /// La apertura una vez pedida la capacidad: cartera (<see cref="LecturaInboundAutoridad"/>), Centro vigente o Documento ya
    /// decidido (<see cref="RecepcionDelCentro"/>), función de la base (que
    /// comprueba la autorización y deja la traza <c>Apertura</c>), carpeta del Tenant del contrato y lectura del original.
    /// La comparte <see cref="ObtenerArchivoParaValidarInboundQueryHandler"/>, que pide además <c>ValidarInbound</c>.
    /// </summary>
    internal static async Task<ContenidoArchivoInboundDto?> AbrirTrasLaCapacidadAsync(
        Guid contratoAccesoId, Guid documentoId, IContratosAccesoQueryContext contratosContext,
        IEvidenciasInboundQueryContext evidenciasContext, IVeredictosInboundQueryContext veredictosContext, IAlcanceDatosService alcanceDatos,
        ICurrentUserService currentUser, ILectorDocumentosInbound lector, IAlmacenOriginalesInbound almacenOriginales,
        CancellationToken cancellationToken, CapturaSombraInbound? sombra = null)
    {
        if (!await LecturaInboundAutoridad.PuedeLeerAsync(contratoAccesoId, contratosContext, alcanceDatos, currentUser, cancellationToken))
            return null;

        if (!await RecepcionDelCentro.AbiertaAsync(contratoAccesoId, contratosContext, cancellationToken)
            && !(await RecepcionDelCentro.DecididosAsync(contratoAccesoId, evidenciasContext, veredictosContext, cancellationToken))
                .Contains(documentoId))
            return null;

        var tenantContratista = await contratosContext.ContratosAcceso
            .Where(c => c.Id == contratoAccesoId)
            .Select(c => c.TenantContratistaId)
            .FirstOrDefaultAsync(cancellationToken);
        if (tenantContratista is not { } tenantPropietario)
            return null;

        // La referencia sale de la función de la base, que ya comprobó la autorización y dejó la traza de la apertura; aun
        // así tiene que ser de la carpeta del Tenant del contrato, y no sale de aquí: solo el contenido y su tipo MIME.
        var usuario = sombra is null ? null : await sombra.UsuarioAutorizadoAsync(contratoAccesoId, cancellationToken);
        (ArchivoInboundDto Archivo, LecturaOficialSombra? Lectura)? apertura = null;
        if (usuario is { } actor)
        {
            try
            {
                apertura = await lector.AperturaSombraAsync(contratoAccesoId, documentoId, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is
                TimeoutException or System.Data.Common.DbException { SqlState: "42883" or "42703" or "42P01" or "0A000" }
                or System.Data.Common.DbException { IsTransient: true, SqlState: not ("57014" or "42501") })
            {
                if (!await sombra!.PuedeReabrirAsync(contratoAccesoId, actor, cancellationToken))
                    return null;
                return await AbrirTrasLaCapacidadAsync(contratoAccesoId, documentoId, contratosContext, evidenciasContext, veredictosContext, alcanceDatos,
                    currentUser, lector, almacenOriginales, cancellationToken);
            }
        }
        var archivo = usuario is null
            ? await lector.ArchivoAutorizadoAsync(contratoAccesoId, documentoId, cancellationToken)
            : apertura?.Archivo;
        if (archivo is null || archivo.DocumentoId != documentoId || !OriginalesInbound.EsDelTenantDelContrato(archivo, tenantPropietario))
            return null;

        byte[] contenido;
        try
        {
            contenido = await OriginalesInbound.LeerAsync(almacenOriginales, archivo, cancellationToken);
        }
        catch (Exception error) when (AperturaDeArchivo.NoLlegoAAbrirse(error))
        {
            return null;
        }
        if (usuario is { } id)
        {
            var resultado = await sombra!.RegistrarAsync(id, contratoAccesoId, archivo, apertura?.Lectura, contenido, cancellationToken);
            if (resultado == ResultadoAperturaSombra.Reabrir)
                return await AbrirTrasLaCapacidadAsync(contratoAccesoId, documentoId, contratosContext, evidenciasContext, veredictosContext, alcanceDatos,
                    currentUser, lector, almacenOriginales, cancellationToken);
            if (resultado != ResultadoAperturaSombra.Entregar)
                return null;
        }
        return new ContenidoArchivoInboundDto(contenido, OriginalesInbound.TipoMime(archivo.ArchivoUrl!));
    }
}

/// <summary>
/// El archivo de un Documento original autorizado, pedido desde la cola de validación (demo Inbound P6): el Gestor CAE del
/// Tenant TCE lo abre para validarlo o rechazarlo. Misma apertura que <see cref="ObtenerArchivoInboundQuery"/> (cartera,
/// función de la base con su traza <c>Apertura</c> en el Tenant de la Empresa contratista, carpeta del Tenant del contrato),
/// y además exige <c>ValidarInbound</c>, la capacidad de la cola: sin ella o sin <c>LeerInbound</c>, null, igual que un
/// Documento no autorizado, revocado, sustituido, de un tipo de salud sin marca o de un contrato de otro Tenant. De un tipo
/// de salud solo se abre el certificado de «solo conclusión de aptitud» (DN-5 (b)), porque la función de la base no deja
/// pasar ningún otro.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerArchivoParaValidarInboundQuery(Guid ContratoAccesoId, Guid DocumentoId) : IRequest<ContenidoArchivoInboundDto?>
{
    public bool ParaLote { get; init; }
}

public class ObtenerArchivoParaValidarInboundQueryHandler(
    IContratosAccesoQueryContext contratosContext, IAlcanceDatosService alcanceDatos, ICurrentUserService currentUser,
    ILectorDocumentosInbound lector, IAlmacenOriginalesInbound almacenOriginales, IAutorizacionInbound autorizacionInbound,
    IEvidenciasInboundQueryContext evidenciasContext, IVeredictosInboundQueryContext veredictosContext,
    IProteccionLoteInbound? proteccion = null, CapturaSombraInbound? sombra = null)
    : IRequestHandler<ObtenerArchivoParaValidarInboundQuery, ContenidoArchivoInboundDto?>
{
    public async Task<ContenidoArchivoInboundDto?> Handle(ObtenerArchivoParaValidarInboundQuery request, CancellationToken cancellationToken)
    {
        // Las dos capacidades, antes de tocar nada: la de la cola y la de la lectura que deja la traza.
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, cancellationToken)
            || !await autorizacionInbound.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken))
            return null;

        var archivo = await ObtenerArchivoInboundQueryHandler.AbrirTrasLaCapacidadAsync(
            request.ContratoAccesoId, request.DocumentoId, contratosContext, evidenciasContext, veredictosContext, alcanceDatos, currentUser,
            lector, almacenOriginales,
            cancellationToken, request.ParaLote ? null : sombra);
        if (!request.ParaLote || archivo is null || proteccion is null
            || await currentUser.ObtenerUsuarioActualIdAsync() is not { } usuario)
            return archivo;

        var huella = Convert.ToHexString(SHA256.HashData(archivo.Contenido)).ToLowerInvariant();
        return archivo with
        {
            AperturaLote = proteccion.Proteger(new AperturaLoteInbound(usuario, request.ContratoAccesoId, request.DocumentoId, huella))
        };
    }
}
