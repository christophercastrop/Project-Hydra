using CaeManager.Application.Common;
using CaeManager.Domain.Common;

namespace CaeManager.Application.Inbound.TrabajadoresContratistas.Commands;

/// <summary>Los ve la Gestora CAE del Tenant TCE: sin jerga interna.</summary>
public static class EscrituraTrabajadorContratistaErrores
{
    /// <summary>Un único error para contrato, Trabajador o destino que no existe, no se ve o no admite el cambio: no sirve de oráculo.</summary>
    public static readonly Error NoEncontrada = Error.Crear(
        "TrabajadorContratista.NoEncontrada",
        "No se puede guardar con estos contratos de acceso. Recarga la lista y comprueba que siguen activos y que la Empresa contratista no ha retirado al Trabajador.");

    /// <summary>También lo ve quien repite un guardado cuya respuesta se perdió: no se atribuye el cambio a otra persona.</summary>
    public static readonly Error Conflicto = Error.Crear(
        ConcurrenciaOptimista.CodigoConflicto,
        "La ficha ha cambiado desde que la abriste. Recarga la lista y comprueba si tu cambio ya está guardado.");

    public static readonly Error CambioDeEquipo = Error.Crear(
        ConcurrenciaOptimista.CodigoConflicto, "El equipo ha cambiado. Vuelve a guardar.");

    /// <summary>Sin el nombre ni ningún dato del Trabajador que ya tiene ese documento.</summary>
    public static readonly Error DniExistente = Error.Crear(
        "TrabajadorContratista.DniExistente",
        "La Empresa contratista ya tiene un Trabajador con ese documento de identidad. No se ha guardado nada.");

    public static readonly Error LimiteLleno = Error.Crear(
        "TrabajadorContratista.LimiteLleno",
        "Uno de los contratos elegidos ya tiene todas sus plazas ocupadas. No se ha guardado nada: quita ese contrato y vuelve a guardar.");

    /// <summary>Con el Centro de baja no entra nadie nuevo. Corregir la ficha de quien ya estaba no lo comprueba.</summary>
    public static readonly Error CentroDeBaja = Error.Crear(
        "TrabajadorContratista.CentroDeBaja",
        "El Centro de uno de los contratos elegidos está de baja y no admite Trabajadores nuevos. No se ha guardado nada: elige otro contrato o restaura antes el Centro.");

    public static readonly Error LimiteDeIntentos = Error.Crear(
        "TrabajadorContratista.LimiteDeIntentos",
        "Has hecho demasiados intentos con documentos de identidad. Espera un rato antes de volver a guardar.");

    public static readonly Error NoDisponible = Error.Crear(
        "TrabajadorContratista.NoDisponible", "Dar de alta y corregir trabajadores de empresas contratistas no está disponible todavía.");

    public static readonly Error SinActuarEnNombreDeOtro = Error.Crear(
        "TrabajadorContratista.SinActuarEnNombreDeOtro",
        "Este cambio solo lo puede hacer una persona con su propia cuenta, no en nombre de otra ni desde un acceso de soporte.");
}