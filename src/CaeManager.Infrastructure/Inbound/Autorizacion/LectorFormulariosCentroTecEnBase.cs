using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Autorizacion;

public sealed class LectorFormulariosCentroTecEnBase(CaeManagerDbContext db) : ILectorFormulariosCentroTec
{
    public Task<T> EnInstantaneaAsync<T>(Func<CancellationToken, Task<T>> lectura, CancellationToken ct) =>
        InstantaneaDeLectura.EjecutarEstrictaAsync(db, lectura, ct);

    public async Task<IReadOnlyList<FormularioDisponibleTec>> DisponiblesAsync(Guid contratoId, CancellationToken ct)
    {
        var filas = await db.Database
            .SqlQuery<Fila>($"SELECT * FROM public.app_inbound_tec_idiomas_formulario({contratoId})")
            .ToListAsync(ct);
        return filas.Select(f => new FormularioDisponibleTec(f.ContratoAccesoId, f.TipoDocumentoId, f.Entidad,
            new(f.PublicacionId, f.RequisitoId, f.Idioma, f.Colectivo))).ToArray();
    }

    private sealed record Fila(Guid ContratoAccesoId, Guid RequisitoId, Guid TipoDocumentoId, string Entidad,
        Guid PublicacionId, string Idioma, bool Colectivo);
}
