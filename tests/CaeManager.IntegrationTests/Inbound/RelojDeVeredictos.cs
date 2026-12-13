using FluentAssertions;
using Npgsql;

namespace CaeManager.IntegrationTests.Inbound;

internal sealed class RelojDeVeredictos(string cadena, string definicion) : TimeProvider
{
    private DateTimeOffset _instante;

    public DateTime AhoraUtc => _instante.UtcDateTime;

    public override DateTimeOffset GetUtcNow() => _instante;

    // Solo en el clon exclusivo de la prueba. Al avanzar, volvemos a partir del disparador original.
    public static async Task<RelojDeVeredictos> FijarAsync(string cadena)
    {
        await using var propietario = new NpgsqlConnection(cadena);
        await propietario.OpenAsync();
        await using var consulta = new NpgsqlCommand(
            "SELECT pg_catalog.pg_get_functiondef('public.veredicto_inbound_solo_avanza()'::regprocedure)", propietario);
        var definicion = (string)(await consulta.ExecuteScalarAsync())!;
        var reloj = new RelojDeVeredictos(cadena, definicion);
        // Partimos de la hora real tras preparar los documentos, con la precisión de PostgreSQL.
        await reloj.FijarInstanteAsync(DateTimeOffset.UtcNow);
        return reloj;
    }

    public Task AvanzarAsync(TimeSpan intervalo) => FijarInstanteAsync(_instante + intervalo);

    private async Task FijarInstanteAsync(DateTimeOffset ahora)
    {
        var instante = ahora.AddTicks(-(ahora.Ticks % TimeSpan.TicksPerMicrosecond));
        var conRelojFijo = definicion.Replace("pg_catalog.clock_timestamp()", $"TIMESTAMPTZ '{instante:O}'", StringComparison.Ordinal);
        conRelojFijo.Should().NotBe(definicion, "la prueba debe fijar el reloj del disparador de veredictos");
        await using var propietario = new NpgsqlConnection(cadena);
        await propietario.OpenAsync();
        await using var instalar = new NpgsqlCommand(conRelojFijo, propietario);
        await instalar.ExecuteNonQueryAsync();
        _instante = instante;
    }
}
