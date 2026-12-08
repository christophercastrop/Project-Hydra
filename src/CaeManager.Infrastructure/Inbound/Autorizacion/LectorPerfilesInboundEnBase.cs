using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Autorizacion;

/// <inheritdoc cref="ILectorPerfilesInbound" />
/// <remarks>
/// Por la función <c>SECURITY DEFINER</c> <c>app_inbound_perfiles_del_contrato</c> de la migración
/// <c>AnadeLecturaPerfilesDelContratoInbound</c> y no por EF: el perfil es del Tenant TEC y RLS lo oculta, como debe, a la
/// conexión del Tenant TCE. Solo pasa el identificador del contrato, parametrizado por EF; el Tenant lector y el usuario los
/// toma la función del contexto firmado. Mismo patrón que <see cref="LectorDocumentosInboundEnBase"/>, también en el rechazo
/// de toda transacción del llamante (<c>LectorPerfilesInboundFueraDeTransaccionTests</c>).
/// </remarks>
public class LectorPerfilesInboundEnBase(CaeManagerDbContext dbContext) : ILectorPerfilesInbound
{
    public async Task<IReadOnlyList<PerfilInboundDto>> PerfilesDelContratoAsync(Guid contratoAccesoId, CancellationToken cancellationToken = default)
    {
        ExigirFueraDeTransaccion();
        var filas = await dbContext.Database.SqlQuery<FilaPerfil>($"SELECT * FROM app_inbound_perfiles_del_contrato({contratoAccesoId})").ToListAsync(cancellationToken);

        return filas
            .Select(p => new PerfilInboundDto(p.TrabajadorId, p.CodigoPuesto, p.CodigosActividades, p.CodigosRiesgos))
            .ToList();
    }

    // La traza de AccesosLecturaInbound la inserta la propia función en la sentencia que da la lectura. Dentro de una
    // transacción del llamante, su rollback la borraría y quedaría una lectura sin registro: se rechaza antes de llamar,
    // tanto la transacción de EF como una ambiental (System.Transactions), en la que Npgsql se alista solo.
    private void ExigirFueraDeTransaccion()
    {
        if (dbContext.Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null)
            throw new InvalidOperationException(
                "La lectura Inbound entre Tenants deja su traza en AccesosLecturaInbound y no puede ir dentro de una " +
                "transacción: un rollback del llamante borraría la traza de una lectura que sí se dio. Llámala fuera de la transacción.");
    }

    // Forma de las filas que devuelve la función: los nombres de propiedad son los de sus columnas de salida.
    private sealed class FilaPerfil
    {
        public Guid TrabajadorId { get; init; }
        public string CodigoPuesto { get; init; } = string.Empty;
        public string[] CodigosActividades { get; init; } = [];
        public string[] CodigosRiesgos { get; init; } = [];
    }
}
