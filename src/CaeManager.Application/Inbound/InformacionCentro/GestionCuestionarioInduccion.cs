using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.InformacionCentro;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.InformacionCentro;

public sealed record InduccionPublicada(DocumentoInformacionCentro Documento, CuestionarioInduccionCentro? Ultimo);

public interface ICuestionariosInduccionCentro
{
    Task<InduccionPublicada?> LeerAsync(Guid documentoId, CancellationToken ct);
    void Agregar(CuestionarioInduccionCentro cuestionario);
}

[AreaDelEncargo("ContratosAcceso")]
public sealed record ConfigurarCuestionarioInduccionCommand(Guid DocumentoId, Guid VersionInformacionId,
    Guid? CuestionarioAnteriorId, int NotaMinimaPorcentaje, IReadOnlyList<PreguntaInduccion> Preguntas)
    : ICommand<Guid>, IComandoInbound;

// Solo para edición del Tenant TCE. Las respuestas correctas nunca forman parte de una consulta del Tenant TEC.
public sealed record EdicionInduccionDto(Guid VersionInformacionId, Guid? CuestionarioId, int Revision,
    int? NotaMinimaPorcentaje, IReadOnlyList<PreguntaInduccion> Preguntas, ResultadoInduccion? Simulacion);

public sealed record SimulacionInduccion(Guid CuestionarioVistoId, IReadOnlyList<int> Respuestas);

[AreaDelEncargo("ContratosAcceso")]
public sealed record ObtenerCuestionarioInduccionQuery(Guid DocumentoId, SimulacionInduccion? Simulacion = null)
    : IRequest<Result<EdicionInduccionDto>>;

internal sealed class AccesoInduccion(ITenantActual tenant, ICurrentUserService usuario, IActorAuditoria auditoria,
    IAlcanceDatosService alcance, IInvalidadorAlcance invalidador, IAutorizacionInbound autorizacion)
{
    internal static Error Conflicto => ConcurrenciaOptimista.Conflicto("el cuestionario o la información del Centro");
    internal static Error Invalido => Error.Crear("Induccion.Invalida", "Revisa las preguntas, las respuestas y la nota mínima.");

    internal async Task<bool> PermiteAsync(Guid propietario, Guid actor, Guid centroId, CancellationToken ct)
    {
        invalidador.Invalidar();
        return propietario != Guid.Empty && actor != Guid.Empty && tenant.TenantId == propietario
            && await usuario.ObtenerUsuarioActualIdAsync() == actor && !await GuardaD12.HayImpersonacionAsync(auditoria)
            && await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, ct)
            && await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, ct)
            && await alcance.OperaDesdeElLadoDeGestionAsync(ct)
            && await alcance.CentroParaGestionVisibleAsync(centroId, ct);
    }
}

public sealed class ConfigurarCuestionarioInduccionCommandHandler(ICuestionariosInduccionCentro datos,
    ITenantActual tenant, ICurrentUserService usuario, IActorAuditoria auditoria, IAlcanceDatosService alcance,
    IInvalidadorAlcance invalidador, IAutorizacionInbound autorizacion, ITransaccionDeComando transaccion,
    IUnitOfWork unidad, TimeProvider reloj) : IRequestHandler<ConfigurarCuestionarioInduccionCommand, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(ConfigurarCuestionarioInduccionCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken)
            || !await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken)
            || await GuardaD12.HayImpersonacionAsync(auditoria) || tenant.TenantId is not { } propietario
            || await usuario.ObtenerUsuarioActualIdAsync() is not { } actor)
            return Result.Fallo<Guid>(AutorizacionInboundErrores.SinCapacidad);

        var acceso = new AccesoInduccion(tenant, usuario, auditoria, alcance, invalidador, autorizacion);
        Guid? guardado = null;
        var resultado = await transaccion.EjecutarAsync(async ct =>
        {
            var actual = await datos.LeerAsync(request.DocumentoId, ct);
            if (actual is null || actual.Documento.TenantId != propietario
                || !await acceso.PermiteAsync(propietario, actor, actual.Documento.CentroId, ct))
                return Result.Fallo(InformacionCentroErrores.DocumentoNoEncontrado);
            if (actual.Documento.VersionVigente.Id != request.VersionInformacionId)
                return Result.Fallo(AccesoInduccion.Conflicto);
            if (guardado.HasValue && actual.Ultimo?.Id == guardado && actual.Ultimo.ConfiguradoPorUsuarioId == actor)
                return Result.Exito();
            if (actual.Ultimo?.Id != request.CuestionarioAnteriorId)
                return Result.Fallo(AccesoInduccion.Conflicto);

            CuestionarioInduccionCentro nuevo;
            try
            {
                nuevo = CuestionarioInduccionCentro.Configurar(actual.Documento, request.VersionInformacionId,
                    request.NotaMinimaPorcentaje, request.Preguntas, actor, reloj.GetUtcNow().UtcDateTime, actual.Ultimo);
            }
            catch (ArgumentException) { return Result.Fallo(AccesoInduccion.Invalido); }
            datos.Agregar(nuevo);
            try
            {
                await unidad.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (ex.InnerException is DbException { SqlState: "23505" or "23514" })
            {
                return Result.Fallo(AccesoInduccion.Conflicto);
            }
            if (!await acceso.PermiteAsync(propietario, actor, actual.Documento.CentroId, ct))
                return Result.Fallo(InformacionCentroErrores.DocumentoNoEncontrado);
            guardado = nuevo.Id;
            return Result.Exito();
        }, cancellationToken);
        return resultado.EsExitoso ? Result.Exito(guardado!.Value) : Result.Fallo<Guid>(resultado.Error);
    }
}

public sealed class ObtenerCuestionarioInduccionQueryHandler(ICuestionariosInduccionCentro datos,
    ITenantActual tenant, ICurrentUserService usuario, IActorAuditoria auditoria, IAlcanceDatosService alcance,
    IInvalidadorAlcance invalidador, IAutorizacionInbound autorizacion)
    : IRequestHandler<ObtenerCuestionarioInduccionQuery, Result<EdicionInduccionDto>>
{
    public async Task<Result<EdicionInduccionDto>> Handle(ObtenerCuestionarioInduccionQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken)
            || !await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken)
            || await GuardaD12.HayImpersonacionAsync(auditoria) || tenant.TenantId is not { } propietario
            || await usuario.ObtenerUsuarioActualIdAsync() is not { } actor)
            return Result.Fallo<EdicionInduccionDto>(AutorizacionInboundErrores.SinCapacidad);

        var acceso = new AccesoInduccion(tenant, usuario, auditoria, alcance, invalidador, autorizacion);
        var actual = await datos.LeerAsync(request.DocumentoId, cancellationToken);
        if (actual is null || actual.Documento.TenantId != propietario
            || !await acceso.PermiteAsync(propietario, actor, actual.Documento.CentroId, cancellationToken))
            return Result.Fallo<EdicionInduccionDto>(InformacionCentroErrores.DocumentoNoEncontrado);

        var ultimo = actual.Ultimo;
        ResultadoInduccion? simulacion = null;
        if (request.Simulacion is { } prueba)
        {
            if (ultimo is null || prueba.CuestionarioVistoId != ultimo.Id)
                return Result.Fallo<EdicionInduccionDto>(AccesoInduccion.Conflicto);
            try { simulacion = ultimo.Evaluar(actual.Documento, prueba.CuestionarioVistoId, prueba.Respuestas); }
            catch (ArgumentException) { return Result.Fallo<EdicionInduccionDto>(AccesoInduccion.Invalido); }
        }
        var final = await datos.LeerAsync(request.DocumentoId, cancellationToken);
        if (final is null || final.Documento.TenantId != propietario || final.Documento.CentroId != actual.Documento.CentroId
            || !await acceso.PermiteAsync(propietario, actor, final.Documento.CentroId, cancellationToken))
            return Result.Fallo<EdicionInduccionDto>(InformacionCentroErrores.DocumentoNoEncontrado);
        if (final.Documento.VersionVigente.Id != actual.Documento.VersionVigente.Id || final.Ultimo?.Id != ultimo?.Id)
            return Result.Fallo<EdicionInduccionDto>(AccesoInduccion.Conflicto);
        return Result.Exito(new EdicionInduccionDto(actual.Documento.VersionVigente.Id, ultimo?.Id,
            ultimo?.Revision ?? 0, ultimo?.NotaMinimaPorcentaje, ultimo?.Preguntas ?? [], simulacion));
    }
}
