using System.Text.Json.Serialization;

namespace CaeManager.Application.BandejaSalida;

/// <summary>
/// Un hecho de dominio que va a la bandeja de salida transaccional del Tenant propietario (IN-41; diseño REC-022, § 5.1).
///
/// <para>
/// <b>Contrato de cada tipo de evento</b>, que su autor fija y no cambia sin subir <see cref="VersionEsquema"/>:
/// <list type="bullet">
/// <item><see cref="Tipo"/> estable y con su módulo (<c>Inbound.ContratoAccesoFinalizado</c>).</item>
/// <item><see cref="ClaveIdempotencia"/> determinista: el mismo hecho da siempre la misma clave, y el índice único
/// (Tenant, Tipo, Clave) impide registrarlo dos veces.</item>
/// <item>El payload son las propiedades públicas del registro que no lleven <see cref="JsonIgnoreAttribute"/>, serializadas
/// con System.Text.Json: <b>solo referencias</b> (identificadores, fechas, códigos de catálogo), nunca nombres ni otros datos
/// personales. Las cuatro propiedades de esta interfaz se marcan <see cref="JsonIgnoreAttribute"/> en la implementación:
/// ya tienen su columna. <c>PayloadEventosDominioSinTextoLibreTests</c> (Architecture) limita los tipos del payload a
/// identificadores, enteros, booleanos, fechas y enumerados: ningún <c>string</c>.</item>
/// </list>
/// </para>
/// </summary>
public interface IEventoDominio
{
    string Tipo { get; }

    short VersionEsquema { get; }

    Guid AgregadoId { get; }

    string ClaveIdempotencia { get; }
}
