using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Inbound.FormulariosCentro;
using CaeManager.Infrastructure.Inbound.FileStorage;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Autorizacion;

public sealed class LectorArchivoFormularioCentroTecEnBase(CaeManagerDbContext db, AdaptadorAlmacenOriginalesInbound almacen)
    : ILectorArchivoFormularioCentroTec
{
    public Task<T?> EnLecturaIndependienteAsync<T>(Func<CancellationToken, Task<T?>> lectura, CancellationToken ct) where T : class =>
        db.Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null
            ? Task.FromResult<T?>(null)
            : InstantaneaDeLectura.EjecutarEstrictaAsync(db, lectura, ct);

    public async Task<ArchivoFormularioCentroTec?> ResolverAsync(Guid contratoId, Guid publicacionId, string idioma, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("La lectura del archivo debe compartir la instantánea del plan documental.");
        var filas = await db.Database
            .SqlQuery<Fila>($"SELECT * FROM public.app_inbound_tec_formulario({contratoId}, {publicacionId}, {idioma})")
            .ToListAsync(ct);
        if (filas.Count != 1 || filas[0] is not { } f || f.PublicacionId != publicacionId
            || f.ContratoAccesoId != contratoId || f.Idioma != idioma || f.ArchivoUrl.Contains('\\')
            || !ClavesDeAlmacen.EsDeLaCarpetaDelTenant(f.ArchivoUrl, f.TenantPropietarioId))
            return null;

        var edicion = new EdicionFormularioCentroTec(f.TenantPropietarioId, f.ContratoAccesoId, f.RequisitoId,
            f.TipoDocumentoId, f.Entidad, f.PublicacionId, f.Idioma, f.VersionId, f.NumeroVersion, f.HuellaSha256,
            f.Formato, f.FilasPorPagina, f.Paso, f.FechaInicio, f.FechaFin, f.Direccion, f.Elementos);
        return new(edicion, token => almacen.AbrirFormularioAsync(f, token));
    }

    internal sealed record Fila(Guid TenantPropietarioId, Guid ContratoAccesoId, Guid RequisitoId, Guid TipoDocumentoId,
        string Entidad, Guid PublicacionId, string Idioma, Guid VersionId, int NumeroVersion, string ArchivoUrl,
        string HuellaSha256, string Formato, int? FilasPorPagina, double? Paso, DateOnly FechaInicio, DateOnly? FechaFin,
        string? Direccion, string Elementos)
    {
        public override string ToString() => nameof(Fila);
    }
}
