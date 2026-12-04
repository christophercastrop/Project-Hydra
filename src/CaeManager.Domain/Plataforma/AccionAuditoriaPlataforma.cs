namespace CaeManager.Domain.Plataforma;

/// <summary>
/// Acción de plataforma que deja rastro en <see cref="RegistroAuditoriaPlataforma"/>. Código estable:
/// se persiste por su nombre y la base lo acota con <c>CK_RegistrosAuditoriaPlataforma_Accion</c>, así
/// que renombrar un valor o añadir uno nuevo exige su migración.
/// </summary>
public enum AccionAuditoriaPlataforma
{
    /// <summary>Rotación ordinaria de la clave de firma de credenciales de acceso (O0-2).</summary>
    RotacionClaveFirmaCredenciales,

    /// <summary>Rotación de emergencia de la clave de firma de credenciales de acceso (O0-2).</summary>
    RotacionEmergenciaClaveFirmaCredenciales,
}
