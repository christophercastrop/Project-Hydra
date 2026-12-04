using System.Reflection;
using System.Text.Json.Serialization;
using CaeManager.Application.BandejaSalida;
using FluentAssertions;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// El payload de un hecho de la bandeja de salida (IN-41) lleva <b>solo referencias</b>: la fila se conserva y no puede
/// convertirse en un almacén paralelo de datos personales. Lo que se serializa son las propiedades públicas de la
/// implementación de <see cref="IEventoDominio"/> que no lleven <see cref="JsonIgnoreAttribute"/> (y lo que se incluya con
/// <see cref="JsonIncludeAttribute"/>); cada una tiene que ser de un tipo sin texto libre: identificadores, enteros, booleanos,
/// fechas, enumerados y sus anulables. Ningún <c>string</c>: las dos propiedades de contrato que lo son
/// (<see cref="IEventoDominio.Tipo"/> y <see cref="IEventoDominio.ClaveIdempotencia"/>) tienen su columna y van con
/// <see cref="JsonIgnoreAttribute"/>, así que esta regla también obliga a marcarlas.
/// </summary>
public class PayloadEventosDominioSinTextoLibreTests
{
    private static readonly HashSet<Type> TiposPermitidos =
    [
        typeof(Guid), typeof(bool),
        typeof(byte), typeof(sbyte), typeof(short), typeof(ushort), typeof(int), typeof(uint), typeof(long), typeof(ulong),
        typeof(DateTime), typeof(DateOnly), typeof(DateTimeOffset),
    ];

    private static readonly Assembly[] EnsambladosDeProduccion =
    [
        typeof(CaeManager.Domain.Common.EntidadConTenant).Assembly,
        typeof(IEventoDominio).Assembly,
        typeof(CaeManager.Infrastructure.BandejaSalida.BandejaSalidaEventos).Assembly,
        typeof(CaeManager.Web.Features.AsistenteIa.DisponibilidadAsistente).Assembly,
    ];

    [Fact]
    public void Ningun_evento_de_dominio_serializa_texto_libre_en_su_payload()
    {
        var eventos = EnsambladosDeProduccion
            .SelectMany(TiposDe)
            .Where(t => typeof(IEventoDominio).IsAssignableFrom(t) && t is { IsAbstract: false, IsInterface: false })
            .ToList();

        // Control del instrumento: si el escaneo no viera el hecho que ya existe, un verde no diría nada.
        eventos.Should().Contain(typeof(CaeManager.Application.Inbound.ContratosAcceso.Eventos.ContratoAccesoFinalizado));

        eventos.SelectMany(Violaciones).Should().BeEmpty(
            "el payload de un hecho lleva solo referencias (identificadores, fechas, códigos de catálogo), nunca texto libre");
    }

    [Fact]
    public void Control_positivo_un_evento_con_texto_en_el_payload_se_detecta()
    {
        Violaciones(typeof(EventoSinteticoConTexto)).Should().BeEquivalentTo(
            new[] { $"{nameof(EventoSinteticoConTexto)}.{nameof(EventoSinteticoConTexto.NombreTrabajador)}: String" });
        Violaciones(typeof(EventoSinteticoConContratoSerializado)).Should().BeEquivalentTo(
            new[] { $"{nameof(EventoSinteticoConContratoSerializado)}.{nameof(IEventoDominio.Tipo)}: String" },
            "una propiedad de contrato sin JsonIgnore iría al payload");
        Violaciones(typeof(EventoSinteticoConTextoIncluido)).Should().ContainSingle();
        Violaciones(typeof(EventoSinteticoCorrecto)).Should().BeEmpty();
    }

    private static IEnumerable<string> Violaciones(Type evento)
    {
        const BindingFlags Instancia = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        foreach (var propiedad in evento.GetProperties(Instancia))
        {
            if (propiedad.GetIndexParameters().Length > 0) continue;
            var publica = propiedad.GetMethod?.IsPublic == true;
            var incluida = propiedad.IsDefined(typeof(JsonIncludeAttribute), inherit: true);
            if (!publica && !incluida) continue;
            if (propiedad.GetCustomAttribute<JsonIgnoreAttribute>(inherit: true) is { Condition: JsonIgnoreCondition.Always })
                continue;

            if (!EsPermitido(propiedad.PropertyType))
                yield return $"{evento.Name}.{propiedad.Name}: {propiedad.PropertyType.Name}";
        }

        foreach (var campo in evento.GetFields(Instancia))
        {
            if (!campo.IsDefined(typeof(JsonIncludeAttribute), inherit: true)) continue;
            if (!EsPermitido(campo.FieldType))
                yield return $"{evento.Name}.{campo.Name}: {campo.FieldType.Name}";
        }
    }

    private static bool EsPermitido(Type tipo)
    {
        var basico = Nullable.GetUnderlyingType(tipo) ?? tipo;
        return basico.IsEnum || TiposPermitidos.Contains(basico);
    }

    private static IEnumerable<Type> TiposDe(Assembly ensamblado)
    {
        try
        {
            return ensamblado.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.OfType<Type>();
        }
    }

    // ── Eventos sintéticos del control positivo ─────────────────────────────

    private abstract record EventoSinteticoBase : IEventoDominio
    {
        [JsonIgnore] public virtual string Tipo => "Pruebas.Sintetico";
        [JsonIgnore] public short VersionEsquema => 1;
        [JsonIgnore] public Guid AgregadoId => Guid.Empty;
        [JsonIgnore] public string ClaveIdempotencia => "k";
    }

    private sealed record EventoSinteticoConTexto(Guid TrabajadorId, string NombreTrabajador) : EventoSinteticoBase;

    private sealed record EventoSinteticoCorrecto(Guid TrabajadorId, DateOnly Fecha, int? Orden, EstadoSintetico Estado)
        : EventoSinteticoBase;

    private sealed record EventoSinteticoConTextoIncluido(Guid TrabajadorId) : EventoSinteticoBase
    {
        [JsonInclude] internal string Nota { get; init; } = "";
    }

    private sealed record EventoSinteticoConContratoSerializado(Guid ContratoId) : IEventoDominio
    {
        public string Tipo => "Pruebas.Sintetico";
        [JsonIgnore] public short VersionEsquema => 1;
        [JsonIgnore] public Guid AgregadoId => ContratoId;
        [JsonIgnore] public string ClaveIdempotencia => "k";
    }

    private enum EstadoSintetico { Uno }
}
