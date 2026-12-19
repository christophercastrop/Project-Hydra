using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.FormulariosCentro;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Plantillas;
using MediatR;

namespace CaeManager.Application.Inbound.FormulariosCentro;

[AreaDelEncargo("ContratosAcceso")]
public sealed record PublicarFormularioCentroCommand(Guid CentroId, Guid RequisitoId,
    Guid PlantillaDocumentoVersionId, Guid VersionRequisitos, string Idioma,
    IReadOnlyList<Guid> CamposAbiertos, IReadOnlyList<Guid> Columnas, int? FilasPorPagina, double? Paso)
    : ICommand<Guid>, IComandoInbound;

[AreaDelEncargo("ContratosAcceso")]
public sealed record RetirarFormularioCentroCommand(Guid CentroId, Guid PublicacionId) : ICommand<Guid>, IComandoInbound;

public sealed record OrigenFormularioCentro(PlantillaRequisitos Requisitos, TipoDocumento Tipo,
    PlantillaDocumento Plantilla, PlantillaDocumentoVersion Version);

public interface IPublicacionesFormularioCentro
{
    Task<Guid?> ClienteEmpresarialAsync(Guid centroId, CancellationToken ct);
    Task<bool> BloquearAsync(Guid centroId, Guid? requisitoId, CancellationToken ct);
    Task<OrigenFormularioCentro?> OrigenAsync(Guid centroId, Guid requisitoId, Guid versionId, CancellationToken ct);
    Task<PublicacionFormularioCentro?> ActivaAsync(Guid centroId, Guid publicacionId, CancellationToken ct);
    Task<bool> GuardarAsync(PublicacionFormularioCentro publicacion, bool nueva, CancellationToken ct);
}

public static class FormularioCentroErrores
{
    public static readonly Error NoDisponible = Error.Crear("FormularioCentro.NoDisponible",
        "El Centro, el requisito o la edición del formulario no está disponible.");
    public static readonly Error Configuracion = Error.Crear("FormularioCentro.Configuracion",
        "Revisa el idioma, los campos y la configuración del formulario.");
}

internal static class GestionFormularioCentro
{
    internal static async Task<Result<Guid>> EjecutarAsync(Guid centroId, Guid? requisitoId, IPublicacionesFormularioCentro publicaciones,
        IAlcanceDatosService alcance, IInvalidadorAlcance invalidador, ICurrentUserService usuario,
        IAutorizacionInbound autorizacion, ISender sender, ITransaccionDeComando transaccion,
        Func<Guid, CancellationToken, Task<Result<Guid>>> cambio, CancellationToken cancellationToken)
    {
        if (await usuario.ObtenerUsuarioActualIdAsync() is not { } actor || actor == Guid.Empty)
            return Result.Fallo<Guid>(AutorizacionInboundErrores.SinCapacidad);

        Guid id = default;
        var resultado = await transaccion.EjecutarConRecuperacionAsync(async ct =>
        {
            invalidador.Invalidar();
            if (await publicaciones.ClienteEmpresarialAsync(centroId, ct) is not { } clienteEmpresarial
                || !await PermitidoAsync(clienteEmpresarial, ct))
                return Result.Fallo(FormularioCentroErrores.NoDisponible);

            if (!await publicaciones.BloquearAsync(centroId, requisitoId, ct))
                return Result.Fallo(FormularioCentroErrores.NoDisponible);
            if (!await ConservaAutoridadAsync(clienteEmpresarial, ct))
                return Result.Fallo(FormularioCentroErrores.NoDisponible);

            var efectuado = await cambio(actor, ct);
            if (efectuado.EsFallido)
                return efectuado;
            if (!await ConservaAutoridadAsync(clienteEmpresarial, ct))
                return Result.Fallo(FormularioCentroErrores.NoDisponible);
            id = efectuado.Valor;
            return efectuado;
        }, cancellationToken);
        return resultado.EsExitoso ? Result.Exito(id) : Result.Fallo<Guid>(resultado.Error);

        async Task<bool> ConservaAutoridadAsync(Guid clienteEmpresarial, CancellationToken ct)
        {
            invalidador.Invalidar();
            return await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, ct)
                && await usuario.ObtenerUsuarioActualIdAsync() == actor
                && await publicaciones.ClienteEmpresarialAsync(centroId, ct) == clienteEmpresarial
                && await PermitidoAsync(clienteEmpresarial, ct)
                && await sender.Send(new LineaInboundVigenteQuery(), ct);
        }

        async Task<bool> PermitidoAsync(Guid clienteEmpresarial, CancellationToken ct) =>
            await ContratoAccesoAutorizacion.GestionableAsync(clienteEmpresarial, alcance, ct)
            && await alcance.CentroVisibleAsync(centroId, ct);
    }
}

public sealed class PublicarFormularioCentroCommandHandler(IAutorizacionInbound autorizacion,
    IPublicacionesFormularioCentro publicaciones, IAlcanceDatosService alcance, IInvalidadorAlcance invalidador,
    ICurrentUserService usuario, ISender sender, ITransaccionDeComando transaccion, TimeProvider reloj)
    : IRequestHandler<PublicarFormularioCentroCommand, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(PublicarFormularioCentroCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo<Guid>(AutorizacionInboundErrores.SinCapacidad);

        return await GestionFormularioCentro.EjecutarAsync(request.CentroId, request.RequisitoId, publicaciones, alcance, invalidador,
            usuario, autorizacion, sender, transaccion, async (actor, ct) =>
            {
                var origen = await publicaciones.OrigenAsync(request.CentroId, request.RequisitoId,
                    request.PlantillaDocumentoVersionId, ct);
                if (origen is null || origen.Version.ArchivoOriginalUrl is not { } referencia
                    || !ClavesDeAlmacen.EsDeLaCarpetaDelTenant(referencia, origen.Version.TenantId)
                    || referencia.Contains('\\'))
                    return Result.Fallo<Guid>(FormularioCentroErrores.NoDisponible);
                if (request.VersionRequisitos == Guid.Empty)
                    return Result.Fallo<Guid>(ConcurrenciaOptimista.Conflicto("la plantilla de requisitos"));
                if (ConcurrenciaOptimista.Verificar(origen.Requisitos, request.VersionRequisitos, "la plantilla de requisitos") is { } error)
                    return Result.Fallo<Guid>(error);
                if (request.CamposAbiertos is null || request.Columnas is null || string.IsNullOrWhiteSpace(request.Idioma))
                    return Result.Fallo<Guid>(FormularioCentroErrores.Configuracion);

                PublicacionFormularioCentro nueva;
                try
                {
                    nueva = PublicacionFormularioCentro.Publicar(origen.Requisitos, request.RequisitoId, origen.Tipo,
                        origen.Plantilla, origen.Version, request.Idioma, request.CamposAbiertos, request.Columnas,
                        request.FilasPorPagina, request.Paso, actor, reloj.GetUtcNow().UtcDateTime);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                {
                    return Result.Fallo<Guid>(FormularioCentroErrores.Configuracion);
                }
                return await publicaciones.GuardarAsync(nueva, true, ct)
                    ? Result.Exito(nueva.Id) : Result.Fallo<Guid>(ConcurrenciaOptimista.Conflicto("el formulario"));
            }, cancellationToken);
    }
}

public sealed class RetirarFormularioCentroCommandHandler(IAutorizacionInbound autorizacion,
    IPublicacionesFormularioCentro publicaciones, IAlcanceDatosService alcance, IInvalidadorAlcance invalidador,
    ICurrentUserService usuario, ISender sender, ITransaccionDeComando transaccion, TimeProvider reloj)
    : IRequestHandler<RetirarFormularioCentroCommand, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(RetirarFormularioCentroCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo<Guid>(AutorizacionInboundErrores.SinCapacidad);

        return await GestionFormularioCentro.EjecutarAsync(request.CentroId, null, publicaciones, alcance, invalidador,
            usuario, autorizacion, sender, transaccion, async (actor, ct) =>
            {
                var activa = await publicaciones.ActivaAsync(request.CentroId, request.PublicacionId, ct);
                if (activa is null)
                    return Result.Fallo<Guid>(FormularioCentroErrores.NoDisponible);
                var ahora = reloj.GetUtcNow().UtcDateTime;
                if (ahora < activa.PublicadaEnUtc)
                    return Result.Fallo<Guid>(ConcurrenciaOptimista.Conflicto("el formulario"));
                activa.Retirar(actor, ahora);
                return await publicaciones.GuardarAsync(activa, false, ct)
                    ? Result.Exito(activa.Id) : Result.Fallo<Guid>(ConcurrenciaOptimista.Conflicto("el formulario"));
            }, cancellationToken);
    }
}
