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
/// sigue dentro de su tolerancia. Nunca nombres. Un tipo que revela salud (art. 9 RGPD) no emite este hecho: ver
/// <see cref="EmisorCaducidadesInbound"/>.
/// </para>
///
/// <para>
/// Clave de idempotencia: contrato, sujeto, tipo, vencimiento y fase. Cada fase se emite una sola vez, la primera vez que el
/// servicio la ve (también si estuvo parado, porque no depende de qué día corre): con tolerancia, primero el caducado
/// <see cref="EnTolerancia"/> y, al acabar ésta, otro fuera de tolerancia; sin tolerancia, solo el segundo. Un documento renovado
/// que vuelve a vencer trae otro vencimiento, y con él otras claves.
/// </para>
/// </summary>
public sealed record DocumentoCaducado(
    Guid ContratoAccesoId,
    Guid CentroId,
    Guid TipoDocumentoId,
    SujetoDelRequisitoInbound Sujeto,
    Guid? TrabajadorOrigenId,
    DateOnly Vencimiento,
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
/// <c>Inbound.DocumentoPorVencer</c> v1 (IN-42): el documento de un requisito obligatorio vence dentro de 30 días o menos y se
/// avisa por la ola más pequeña que lo cubre (30, 15 o 7: <see cref="OlaAvisoVencimientoInbound"/>, los plazos del selector de
/// reclamación IN-52a), contados en el día de negocio en que corrió el servicio. Un requisito emite como mucho un hecho por ola,
/// aunque se haya saltado el día exacto.
///
/// <para>
/// Payload v1, solo referencias, igual que <see cref="DocumentoCaducado"/>. Clave de idempotencia: contrato, sujeto, tipo,
/// vencimiento y ola.
/// </para>
/// </summary>
public sealed record DocumentoPorVencer(
    Guid ContratoAccesoId,
    Guid CentroId,
    Guid TipoDocumentoId,
    SujetoDelRequisitoInbound Sujeto,
    Guid? TrabajadorOrigenId,
    OlaAvisoVencimientoInbound Ola,
    DateOnly Vencimiento,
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
