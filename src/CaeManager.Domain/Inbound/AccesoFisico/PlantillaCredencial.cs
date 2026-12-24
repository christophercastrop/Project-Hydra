using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.AccesoFisico;

/// <summary>
/// Los ocho campos que el Tenant TCE puede activar en el carné del Trabajador (tarjeta 42 de la maqueta de Inbound, plan de
/// control de acceso físico § AF-16). La lista es cerrada y es lista blanca: no hay ningún valor para un dato médico ni para
/// el motivo de un bloqueo, y la base repite la misma lista en <c>CK_PlantillasCredencial_SoloCamposPermitidos</c>. Un valor
/// nuevo exige migración que amplíe ese CHECK, y no puede ser de esas dos clases.
/// </summary>
public enum CampoOpcionalCredencial
{
    /// <summary>La foto del Trabajador, si la Empresa contratista la ha subido.</summary>
    Foto,

    /// <summary>La Empresa contratista (o Subcontrata) para la que trabaja en el Centro.</summary>
    EmpresaContratista,

    /// <summary>Los Centros del Tenant TCE en los que puede entrar.</summary>
    CentrosAutorizados,

    /// <summary>Hasta cuándo vale el carné según su acceso.</summary>
    FechaValidez,

    /// <summary>Los cuatro últimos caracteres del DNI o NIE, para cotejar con el documento.</summary>
    DocumentoIdentidadParcial,

    /// <summary>El logotipo del Cliente empresarial (el Tenant TCE) en la cabecera.</summary>
    LogotipoCliente,

    /// <summary>El teléfono de emergencias que figura en la información de cada Centro.</summary>
    TelefonoEmergenciasCentro,

    /// <summary>Una frase corta al pie, igual para todos los carnés (<see cref="PlantillaCredencial.TextoLibre"/>).</summary>
    TextoLibre,
}

/// <summary>
/// El color de la tarjeta del carné, de una lista cerrada de seis: ninguno es rojo, verde ni ámbar, que en TALVEG indican
/// estados. Se guarda la clave, no el tono. La base repite la lista en <c>CK_PlantillasCredencial_ColorPermitido</c>.
/// </summary>
public enum ColorCarne
{
    Azul,
    Petroleo,
    Ciruela,
    Pizarra,
    Vino,
    Cafe,
}

/// <summary>
/// Plantilla de credencial del Tenant TCE (AF-16a): qué campos lleva el carné de los Trabajadores que entran a sus Centros.
/// Una por Tenant TCE (índice único en <c>TenantId</c>), que es su Tenant propietario. Nombre del Trabajador, puesto y QR
/// van siempre (<see cref="CamposFijos"/>) y no se guardan: no son configurables.
///
/// <para>
/// <b>Nunca datos médicos ni motivo de bloqueo.</b> No es una regla que se compruebe sobre un valor: es que el modelo no
/// puede expresarlos. <see cref="CampoOpcionalCredencial"/> no tiene ningún valor para ellos, <see cref="Configurar"/>
/// rechaza un valor fuera de la lista y la base, con un CHECK de lista blanca, rechaza cualquier código que no sea uno de
/// los ocho aunque la escritura se salte el dominio. El texto libre es el único hueco: es una frase del Tenant, igual en todos
/// los carnés y nunca de un Trabajador, con 60 caracteres como máximo; que no lleve un dato de salud lo pide la pantalla
/// (AF-16b), no lo puede garantizar ningún CHECK.
/// </para>
///
/// <para>
/// <b>Por omisión, nada.</b> Sin plantilla guardada el carné lleva solo los campos fijos (<see cref="PorOmision"/>, que no se
/// persiste): minimización por defecto. El texto libre solo se guarda si su campo está activo.
/// </para>
/// </summary>
public class PlantillaCredencial : EntidadBase
{
    public const int LongitudMaximaTextoLibre = 60;

    /// <summary>Lo que lleva cualquier carné, con o sin plantilla. Informativo: no se guarda ni se desactiva.</summary>
    public static IReadOnlyList<string> CamposFijos { get; } = ["NombreTrabajador", "Puesto", "CodigoQr"];

    // Persistido como text[] con los nombres del enum (mismo patrón que RequisitoPlantilla._equivalencias).
    private List<string> _camposOpcionales = [];

    /// <summary>Los campos opcionales activos, sin repetir y en el orden del enum.</summary>
    public IReadOnlyList<CampoOpcionalCredencial> CamposOpcionales =>
        _camposOpcionales.Select(Enum.Parse<CampoOpcionalCredencial>).ToList();

    /// <summary>Solo con <see cref="CampoOpcionalCredencial.TextoLibre"/> activo; nulo en otro caso.</summary>
    public string? TextoLibre { get; private set; }

    /// <summary>El color de la tarjeta; azul mientras el Tenant TCE no elige otro.</summary>
    public ColorCarne Color { get; private set; } = ColorCarne.Azul;

    public Guid ActualizadaPorUsuarioId { get; private set; }
    public DateTime ActualizadaEnUtc { get; private set; }

    private PlantillaCredencial()
    {
    }

    /// <summary>La que vale mientras el Tenant TCE no guarda ninguna: solo los campos fijos. No se persiste.</summary>
    public static PlantillaCredencial PorOmision() => new();

    public static PlantillaCredencial Crear(
        IEnumerable<CampoOpcionalCredencial> campos, string? textoLibre, Guid usuarioId, DateTime ahoraUtc)
    {
        var plantilla = new PlantillaCredencial();
        plantilla.Configurar(campos, textoLibre, usuarioId, ahoraUtc);
        return plantilla;
    }

    /// <summary>
    /// Sustituye la configuración entera. Lanza <see cref="InvalidOperationException"/> si un campo no es de la lista
    /// cerrada o si el texto libre está activo y vacío o pasa de <see cref="LongitudMaximaTextoLibre"/> caracteres.
    /// </summary>
    public void Configurar(IEnumerable<CampoOpcionalCredencial> campos, string? textoLibre, Guid usuarioId, DateTime ahoraUtc)
    {
        ArgumentNullException.ThrowIfNull(campos);
        if (usuarioId == Guid.Empty)
            throw new InvalidOperationException("Falta el usuario que configura la plantilla de credencial.");

        var activos = campos.Distinct().ToList();
        if (activos.Any(c => !Enum.IsDefined(c)))
            throw new InvalidOperationException(
                "El carné solo admite los campos opcionales de la lista cerrada: nunca datos médicos ni el motivo de un bloqueo.");

        string? texto = null;
        if (activos.Contains(CampoOpcionalCredencial.TextoLibre))
        {
            texto = textoLibre?.Trim();
            if (string.IsNullOrEmpty(texto))
                throw new InvalidOperationException("Escribe el texto libre del carné o desactívalo.");
            if (texto.Length > LongitudMaximaTextoLibre)
                throw new InvalidOperationException(
                    $"El texto libre del carné no puede pasar de {LongitudMaximaTextoLibre} caracteres.");
            // Una sola línea impresa; un carácter de control (\0 incluido, que PostgreSQL rechaza en text) no se guarda.
            if (texto.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029'))
                throw new InvalidOperationException("El texto libre del carné es una sola línea, sin caracteres de control.");
        }

        _camposOpcionales = activos.Order().Select(c => c.ToString()).ToList();
        TextoLibre = texto;
        ActualizadaPorUsuarioId = usuarioId;
        ActualizadaEnUtc = ahoraUtc;
    }

    /// <summary>Cambia solo el color. Lanza <see cref="InvalidOperationException"/> si no es uno de los seis.</summary>
    public void CambiarColor(ColorCarne color, Guid usuarioId, DateTime ahoraUtc)
    {
        if (usuarioId == Guid.Empty)
            throw new InvalidOperationException("Falta el usuario que configura la plantilla de credencial.");
        if (!Enum.IsDefined(color))
            throw new InvalidOperationException("Elige uno de los colores disponibles para el carné.");

        Color = color;
        ActualizadaPorUsuarioId = usuarioId;
        ActualizadaEnUtc = ahoraUtc;
    }
}
