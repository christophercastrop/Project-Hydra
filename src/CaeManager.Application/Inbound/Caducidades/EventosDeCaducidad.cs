using System.Text.Json.Serialization;
using CaeManager.Application.BandejaSalida;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;

namespace CaeManager.Application.Inbound.Caducidades;

/// <summary>
/// <c>Inbound.DocumentoCaducado</c> v1 (IN-42): el documento con el que un sujeto (la Empresa contratista o un Trabajador)
/// acredita un requisito obligatorio de un contrato de acceso ya venció, en el día de negocio en que lo detectó el servicio
/// diario de caducidades. Es el disparador de la cadena C-1 del plan Inbound § 3.2; todavía no tiene suscriptores.
///
/// <para>
/// Payload v1, solo referencias: el contrato, el Centro, el tipo de documento (el del requisito), el sujeto, el vencimiento y si
/// sigue dentro de su tolerancia. Nunca nombres. Si el tipo revela salud (art. 9 RGPD), <see cref="Vencimiento"/> va vacío, como
/// en el selector de reclamación (IN-52a, Chris 2026-12-02, «Ocultarla en ambos»); y como la clave lo contiene, se guarda con
/// huella (ver <see cref="ClavesDeCaducidadInbound"/>).
/// </para>
///
/// <para>
/// Clave de idempotencia: contrato, sujeto, tipo y vencimiento. Un documento caduca una sola vez: el hecho se emite la primera
/// vez que el servicio lo ve vencido (también si estuvo parado, porque no depende de qué día corre) y no se repite cada día. Un
/// documento renovado que vuelve a vencer trae otro vencimiento, y con él otra clave.
/// </para>
/// </summary>
public sealed record DocumentoCaducado(
    Guid ContratoAccesoId,
    Guid CentroId,
    Guid TipoDocumentoId,
    SujetoDelRequisitoInbound Sujeto,
    Guid? TrabajadorOrigenId,
    DateOnly? Vencimiento,
    bool EnTolerancia,
    [property: JsonIgnore] string Clave) : IEventoDominio
{
    public const string TipoEstable = "Inbound.DocumentoCaducado";

    [JsonIgnore]
    public string Tipo => TipoEstable;

    [JsonIgnore]
    public short VersionEsquema => 1;

    [JsonIgnore]
    public Guid AgregadoId => ContratoAccesoId;

    [JsonIgnore]
    public string ClaveIdempotencia => Clave;
}

/// <summary>
/// <c>Inbound.DocumentoPorVencer</c> v1 (IN-42): el documento de un requisito obligatorio vence exactamente dentro de 30, 15 o 7
/// días (<see cref="OlaAvisoVencimientoInbound"/>, los plazos del selector de reclamación IN-52a), contados en el día de negocio
/// en que corrió el servicio. Un requisito emite como mucho un hecho por ola.
///
/// <para>
/// Payload v1, solo referencias, igual que <see cref="DocumentoCaducado"/>. Si el tipo revela salud, ni <see cref="Vencimiento"/>
/// ni <see cref="Ola"/> (que con el día daría la fecha) salen en el payload. Clave de idempotencia: contrato, sujeto, tipo,
/// vencimiento y ola.
/// </para>
/// </summary>
public sealed record DocumentoPorVencer(
    Guid ContratoAccesoId,
    Guid CentroId,
    Guid TipoDocumentoId,
    SujetoDelRequisitoInbound Sujeto,
    Guid? TrabajadorOrigenId,
    OlaAvisoVencimientoInbound? Ola,
    DateOnly? Vencimiento,
    [property: JsonIgnore] string Clave) : IEventoDominio
{
    public const string TipoEstable = "Inbound.DocumentoPorVencer";

    [JsonIgnore]
    public string Tipo => TipoEstable;

    [JsonIgnore]
    public short VersionEsquema => 1;

    [JsonIgnore]
    public Guid AgregadoId => ContratoAccesoId;

    [JsonIgnore]
    public string ClaveIdempotencia => Clave;
}
