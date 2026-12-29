using System.Security.Cryptography;
using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.FormulariosCentro;
using MediatR;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Inbound.FormulariosCentro;

[AreaDelEncargo("AutorizacionesLectura")]
public sealed record GenerarFormularioCentroTecCommand(DescargarFormularioCentroTecQuery Solicitud)
    : ICommand<DescargaFormularioCentroTec>
{
    public override string ToString() => nameof(GenerarFormularioCentroTecCommand);
}

public interface IGeneracionesFormularioCentroTec
{
    Task<bool> GuardarAsync(IReadOnlyList<GeneracionFormularioCentroTec> generaciones, CancellationToken ct);
}

public sealed class GenerarFormularioCentroTecCommandHandler(IAutorizacionInbound autorizacion, ITenantActual tenant,
    ICurrentUserService usuario, ISender mediador, IFileStorageService almacen, IGeneracionesFormularioCentroTec registro,
    ITransaccionDeComando transaccion, ILogger<GenerarFormularioCentroTecCommandHandler> logger,
    IAdministradorDelTenantPropietario cuentas)
    : IRequestHandler<GenerarFormularioCentroTecCommand, Result<DescargaFormularioCentroTec>>
{
    public async Task<Result<DescargaFormularioCentroTec>> Handle(GenerarFormularioCentroTecCommand request, CancellationToken ct)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.ParticipanteTec, ct))
            return Result.Fallo<DescargaFormularioCentroTec>(AutorizacionInboundErrores.SinCapacidad);
        if (!await AutorizacionLecturaAutoridad.EsAdministradorAsync(usuario))
            return Result.Fallo<DescargaFormularioCentroTec>(AutorizacionLecturaAutoridad.SoloAdministrador);
        if (tenant.TenantId is not { } tec || tec == Guid.Empty || request.Solicitud is null
            || await usuario.ObtenerUsuarioActualIdAsync() is not { } actor || actor == Guid.Empty
            || await usuario.ObtenerTenantOrigenIdAsync() is not { } origen || origen == Guid.Empty
            || cuentas is null)
            return Fallo();

        if (!await VigenteAsync(ct))
            return Fallo();

        var descarga = await mediador.Send(request.Solicitud, ct);
        if (descarga is null)
            return Fallo();

        var claves = new List<string>();
        var compensaciones = new List<Func<Task>>();
        var conservar = false;
        var entregar = false;
        try
        {
            var edicion = descarga.Edicion;
            var huellas = new List<string>();
            foreach (var copia in descarga.Copias)
            {
                if (tenant.TenantId != tec)
                    return Fallo();
                var (clave, deshacer) = await almacen.GuardarReversibleAsync(copia.Pdf, "formulario.pdf", ct);
                compensaciones.Add(deshacer);
                if (!ClavesDeAlmacen.EsDeLaCarpetaDelTenant(clave, tec) || claves.Contains(clave))
                    return Fallo();
                claves.Add(clave);
                huellas.Add(Convert.ToHexStringLower(SHA256.HashData(copia.Pdf)));
            }
            var fecha = DateTime.UtcNow;
            var resultado = await transaccion.EjecutarConRecuperacionAsync(async token =>
            {
                if (!await VigenteAsync(token))
                    return Result.Fallo(FormularioCentroErrores.NoDisponible);
                var filas = descarga.Copias.Select((copia, indice) => new GeneracionFormularioCentroTec(
                    tec, edicion.TenantPropietarioId, descarga.CentroId, edicion.ContratoAccesoId,
                    descarga.EmpresaId, edicion.RequisitoId, edicion.TipoDocumentoId, edicion.PublicacionId,
                    edicion.VersionId, edicion.NumeroVersion, edicion.Idioma, claves[indice], huellas[indice],
                    actor, fecha, copia.ObligatoriosVacios.Count > 0 || copia.ValoresNoReconocidos.Count > 0,
                    copia.Trabajadores.Select(id => descarga.Asignaciones[id]).ToArray())).ToArray();
                if (!await registro.GuardarAsync(filas, token) || !await VigenteAsync(token))
                    return Result.Fallo(FormularioCentroErrores.NoDisponible);
                descarga.Generaciones = filas.Select(f => f.Id).ToArray();
                return Result.Exito();
            }, ct);
            if (!resultado.EsExitoso)
                return Fallo();
            conservar = true;
            if (!await VigenteAsync(ct))
                return Fallo();
            entregar = true;
            return Result.Exito(descarga);
        }
        catch (ConfirmacionDeComandoInciertaException)
        {
            conservar = true;
            throw;
        }
        finally
        {
            if (!entregar)
                descarga.Dispose();
            if (!conservar)
            {
                foreach (var deshacer in compensaciones)
                {
                    try { await deshacer(); }
                    catch (Exception) { logger.LogWarning("No se pudo retirar una copia temporal del formulario de Centro."); }
                }
            }
        }

        async Task<bool> VigenteAsync(CancellationToken token) =>
            tenant.TenantId == tec
            && await AutorizacionLecturaAutoridad.SigueSiendoAdministradorAsync(usuario, cuentas, actor, origen, token)
            && await autorizacion.TieneAsync(CapacidadInbound.ParticipanteTec, token)
            && tenant.TenantId == tec;

        static Result<DescargaFormularioCentroTec> Fallo() => Result.Fallo<DescargaFormularioCentroTec>(FormularioCentroErrores.NoDisponible);
    }
}
