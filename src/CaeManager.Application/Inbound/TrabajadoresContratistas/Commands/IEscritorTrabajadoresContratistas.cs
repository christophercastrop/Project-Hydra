using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Trabajadores;

namespace CaeManager.Application.Inbound.TrabajadoresContratistas.Commands;

/// <summary>
/// El alta y la corrección de un Trabajador del Tenant TEC por el Tenant TCE, con sus asignaciones, por las funciones
/// <c>app_inbound_tce_alta_trabajador</c> y <c>app_inbound_tce_corregir_trabajador</c>. La base toma el Tenant TCE y el usuario
/// del contexto firmado, comprueba el contrato, la autorización de lectura y la relación con el Trabajador, y escribe el
/// cambio y su registro en los dos Tenants dentro de la transacción de quien llama.
/// <para>
/// No comprueba la capacidad, el lado de gestión, el ámbito efectivo ni el interruptor: lo hace
/// <see cref="AutoridadEscrituraTrabajadorContratista"/>, su único consumidor.
/// </para>
/// </summary>
public interface IEscritorTrabajadoresContratistas
{
    /// <summary>Los bloqueos compartidos de cartera del Actor y de su equipo, como en la decisión de una asignación.</summary>
    Task<IReadOnlySet<Guid>> BloquearCarteraAsync(Guid usuarioId, CancellationToken cancellationToken = default);

    /// <param name="contratoAccesoId">Con destinos, tiene que ser uno de ellos.</param>
    /// <param name="trabajadorId">El Id del alta: el mismo en todos los reintentos.</param>
    Task<EscrituraTrabajadorLeida> DarDeAltaAsync(
        Guid contratoAccesoId, Guid trabajadorId, DatosTrabajadorContratista datos, TipoContratacion tipoContratacion,
        IReadOnlyList<DestinoTrabajadorContratista> destinos, ViaDeRegistro via, CancellationToken cancellationToken = default);

    /// <param name="version">La versión que vio quien corrige: si ya cambió, <see cref="RespuestaEscrituraTrabajador.Conflicto"/>.</param>
    Task<EscrituraTrabajadorLeida> CorregirAsync(
        Guid contratoAccesoId, Guid trabajadorId, Guid version, DatosTrabajadorContratista datos,
        IReadOnlyList<DestinoTrabajadorContratista> destinos, ViaDeRegistro via, CancellationToken cancellationToken = default);
}

/// <param name="Dni">Normalizado: mayúsculas, sin separadores.</param>
public sealed record DatosTrabajadorContratista(string Nombre, string Apellidos, string Dni, string? Puesto);

/// <summary>Un contrato al que asignar y el Id de su asignación, el mismo en todos los reintentos.</summary>
public sealed record DestinoTrabajadorContratista(Guid ContratoAccesoId, Guid AsignacionId);

/// <summary>Desde dónde operaba la persona. Solo describe la fila de auditoría del Tenant TCE: no autoriza.</summary>
public sealed record ViaDeRegistro(TipoViaAccesoAuditoria Via, Guid? Id);

/// <param name="ContratosPorConfirmar">Los destinos que ya tenían una asignación por confirmar: siguen así.</param>
public sealed record EscrituraTrabajadorLeida(
    RespuestaEscrituraTrabajador Respuesta, IReadOnlyList<Guid> ContratosPorConfirmar);

/// <summary>Qué respondió la función. Nunca datos del Tenant TEC.</summary>
public enum RespuestaEscrituraTrabajador
{
    Creado,
    Corregido,

    /// <summary>Los datos ya eran esos y no había nada que asignar: no escribe.</summary>
    SinCambios,

    /// <summary>La ficha cambió desde que se leyó: no escribe.</summary>
    Conflicto,

    /// <summary>Otro Trabajador del Tenant TEC tiene ese documento. No guarda la ficha, y registra y cuenta el intento.</summary>
    DniExistente,

    /// <summary>Un destino tiene el límite lleno. No guarda la ficha ni las asignaciones, y registra y cuenta el intento.</summary>
    SuperaCupo,

    /// <summary>Una sola forma para todo contrato, Trabajador o destino que no admite la escritura, sin decir cuál ni por qué.</summary>
    NoEncontrada,

    /// <summary>Demasiados intentos con documentos de identidad (54000). La transacción queda abortada.</summary>
    LimiteDeIntentos,

    /// <summary>La función lo negó (42501). La transacción queda abortada.</summary>
    Denegado,
}