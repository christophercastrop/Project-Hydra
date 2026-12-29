using System.Security.Cryptography;
using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.HerramientasPdf;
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
public sealed record SubirFormularioCentroTecCommand(Guid GeneracionId, Guid? AnteriorEsperadaId, Stream Pdf, long Longitud)
    : ICommand<ReciboFormularioCentroTec>
{
    public override string ToString() => nameof(SubirFormularioCentroTecCommand);
}

public sealed record ReciboFormularioCentroTec(Guid DevolucionId, int NumeroVersion, bool EdicionAnterior);
public sealed record EstadoDevolucionCentroTec(GeneracionFormularioCentroTec Copia,
    DevolucionFormularioCentroTec? Ultima, bool EdicionAnterior);

public interface IDevolucionesFormularioCentroTec
{
    bool AdmiteOperacionIndependiente { get; }
    Task<PaginaCopiasFormularioTec> ListarAsync(Guid tenantTecId, ObtenerCopiasFormularioCentroTecQuery consulta, CancellationToken ct);
    Task<EstadoDevolucionCentroTec?> ObtenerAsync(Guid generacionId, CancellationToken ct);
    Task<bool> GuardarAsync(DevolucionFormularioCentroTec devolucion, CancellationToken ct);
}

public sealed class SubirFormularioCentroTecCommandHandler(IAutorizacionInbound autorizacion, ITenantActual tenant,
    ICurrentUserService usuario, IFileStorageService almacen, IDevolucionesFormularioCentroTec registro,
    ITransaccionDeComando transaccion, IPresupuestoMemoriaDocumentos memoria, IMedidorPaginasPdf medidor,
    ILogger<SubirFormularioCentroTecCommandHandler> logger,
    IAdministradorDelTenantPropietario cuentas)
    : IRequestHandler<SubirFormularioCentroTecCommand, Result<ReciboFormularioCentroTec>>
{
    public static readonly Error PdfInvalido = Error.Crear("FormularioCentro.PdfInvalido",
        "Selecciona un PDF de hasta 10 MB con el formulario firmado.");
    public static readonly Error SinCambios = Error.Crear("FormularioCentro.SinCambios",
        "El archivo coincide con la copia sin firmar o con la última devolución. Selecciona la nueva versión firmada.");
    public static readonly Error Desactualizado = Error.Crear("FormularioCentro.Desactualizado",
        "La devolución ha cambiado. Actualiza la lista y revisa la última versión antes de corregirla.");

    public async Task<Result<ReciboFormularioCentroTec>> Handle(SubirFormularioCentroTecCommand request, CancellationToken ct)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.ParticipanteTec, ct))
            return Fallo(AutorizacionInboundErrores.SinCapacidad);
        if (!await AutorizacionLecturaAutoridad.EsAdministradorAsync(usuario))
            return Fallo(AutorizacionLecturaAutoridad.SoloAdministrador);
        if (tenant.TenantId is not { } tec || tec == Guid.Empty || request.GeneracionId == Guid.Empty
            || !registro.AdmiteOperacionIndependiente
            || await usuario.ObtenerUsuarioActualIdAsync() is not { } actor || actor == Guid.Empty
            || await usuario.ObtenerTenantOrigenIdAsync() is not { } origen || origen == Guid.Empty
            || cuentas is null)
            return Fallo(FormularioCentroErrores.NoDisponible);

        var inicial = await registro.ObtenerAsync(request.GeneracionId, ct);
        if (inicial is null || inicial.Copia.TenantId != tec || !await VigenteAsync(ct))
            return Fallo(FormularioCentroErrores.NoDisponible);
        if (inicial.Ultima?.Id != request.AnteriorEsperadaId)
            return Fallo(Desactualizado);
        if (request.Pdf is not { CanRead: true } || request.Longitud is < 1 or > LimitesArchivoSubido.TamanoMaximoBytes)
            return Fallo(PdfInvalido);
        if (!memoria.TryReservar(request.Longitud * 4, out var reserva))
            throw new PresupuestoMemoriaAgotadoException();

        IDisposable? reservado = reserva;
        var contenido = new byte[(int)request.Longitud];
        Func<Task>? compensar = null;
        try
        {
            try
            {
                await request.Pdf.ReadExactlyAsync(contenido, ct);
            }
            catch (EndOfStreamException)
            {
                return Fallo(PdfInvalido);
            }
            if (await request.Pdf.ReadAsync(new byte[1], ct) != 0
                || !ValidadorFirmaArchivo.EsDocumentoValido(contenido, "firmado.pdf")
                || contenido.AsSpan().LastIndexOf("%%EOF"u8) < 0 || (await medidor.MedirAsync(contenido, ct)).EsFallido)
                return Fallo(PdfInvalido);
            reserva.ReducirA(request.Longitud);

            var huella = Convert.ToHexStringLower(SHA256.HashData(contenido));
            if (huella == inicial.Copia.HuellaSha256 || huella == inicial.Ultima?.HuellaSha256)
                return Fallo(SinCambios);
            if (!await VigenteAsync(ct))
                return Fallo(FormularioCentroErrores.NoDisponible);
            var (clave, deshacer) = await almacen.GuardarReversibleAsync(contenido, "firmado.pdf", ct);
            compensar = deshacer;
            if (!ClavesDeAlmacen.EsDeLaCarpetaDelTenant(clave, tec))
                return Fallo(FormularioCentroErrores.NoDisponible);

            ReciboFormularioCentroTec? recibo = null;
            var resultado = await transaccion.EjecutarConRecuperacionAsync(async token =>
            {
                if (!await VigenteAsync(token))
                    return Result.Fallo(FormularioCentroErrores.NoDisponible);
                var actual = await registro.ObtenerAsync(request.GeneracionId, token);
                if (actual is null || actual.Copia.TenantId != tec || !await VigenteAsync(token))
                    return Result.Fallo(FormularioCentroErrores.NoDisponible);
                if (actual.Ultima?.Id != request.AnteriorEsperadaId)
                    return Result.Fallo(Desactualizado);
                var fila = DevolucionFormularioCentroTec.Registrar(actual.Copia, actual.Ultima, request.AnteriorEsperadaId,
                    clave, huella, actor, DateTime.UtcNow);
                if (!await registro.GuardarAsync(fila, token))
                    return Result.Fallo(Desactualizado);
                if (!await VigenteAsync(token))
                    return Result.Fallo(FormularioCentroErrores.NoDisponible);
                recibo = new(fila.Id, fila.NumeroVersion, fila.EdicionAnterior);
                return Result.Exito();
            }, ct);
            if (!resultado.EsExitoso)
                return Fallo(resultado.Error);
            compensar = null;
            return Result.Exito(recibo!);
        }
        catch (EntradaPdfRetenidaException retenida)
        {
            // No consta que terminara el proceso que recibió el PDF: su reserva no se devuelve.
            retenida.RetenerHastaQueTermine(reservado);
            reservado = null;
            throw new PresupuestoMemoriaAgotadoException();
        }
        catch (ConfirmacionDeComandoInciertaException)
        {
            compensar = null;
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(contenido);
            if (compensar is not null)
            {
                try { await compensar(); }
                catch (Exception) { logger.LogWarning("No se pudo retirar una devolución temporal de un formulario de Centro."); }
            }

            reservado?.Dispose();
        }

        async Task<bool> VigenteAsync(CancellationToken token) =>
            tenant.TenantId == tec
            && await AutorizacionLecturaAutoridad.SigueSiendoAdministradorAsync(usuario, cuentas, actor, origen, token)
            && await autorizacion.TieneAsync(CapacidadInbound.ParticipanteTec, token)
            && tenant.TenantId == tec;

        static Result<ReciboFormularioCentroTec> Fallo(Error error) => Result.Fallo<ReciboFormularioCentroTec>(error);
    }
}
