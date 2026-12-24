using CaeManager.Application.Comunicaciones;
using CaeManager.Domain.Comunicaciones;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Comunicaciones;

/// <summary>Qué vínculo se sigue. Que el mensaje acabe ahí se prueba con el contexto real en Web.Tests.</summary>
public class DestinoDeVinculacionTests
{
    private static readonly DateTime Inicio = new(2026, 12, 22, 10, 0, 0, DateTimeKind.Utc);

    private readonly ConversacionRepositorioFalso _conversaciones = new();
    private readonly ComunicacionesQueryContextFalso _comunicaciones = new();
    private readonly Guid _titular = Guid.NewGuid();
    private readonly Conversacion _origen;

    public DestinoDeVinculacionTests() => _origen = Hilo();

    [Fact]
    public async Task Del_origen_se_sigue_el_ultimo_vinculo_y_de_cada_destino_el_primero_posterior()
    {
        var (anterior, intermedia, ultima, otra) = (Hilo(), Hilo(), Hilo(), Hilo());
        Vincular(_origen, anterior, 0);
        Vincular(intermedia, anterior, 5);
        Vincular(_origen, intermedia, 10);
        Vincular(intermedia, ultima, 20);
        Vincular(intermedia, otra, 30);

        (await BuscarAsync()).Should().Be(ultima.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Con_dos_vinculos_a_la_vez_a_conversaciones_distintas_no_se_sabe_y_es_la_de_origen(bool enElOrigen)
    {
        var (intermedia, una, otra) = (Hilo(), Hilo(), Hilo());
        Vincular(_origen, intermedia, 0);
        var bifurcada = enElOrigen ? _origen : intermedia;
        Vincular(bifurcada, una, 10);
        Vincular(bifurcada, otra, 10);

        (await BuscarAsync()).Should().Be(_origen.Id);
    }

    [Theory]
    [InlineData(DestinoDeVinculacion.MaximoVinculos, true)]
    [InlineData(DestinoDeVinculacion.MaximoVinculos + 1, false)]
    public async Task La_cadena_se_sigue_hasta_el_tope(int vinculos, bool llega)
    {
        var actual = _origen;
        for (var i = 0; i < vinculos; i++)
        {
            var siguiente = Hilo();
            Vincular(actual, siguiente, i);
            actual = siguiente;
        }

        (await BuscarAsync()).Should().Be(llega ? actual.Id : _origen.Id);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    public async Task Una_cadena_que_vuelve_al_origen_termina_en_el(int minutosDespues)
    {
        var intermedia = Hilo();
        Vincular(_origen, intermedia, 0);
        Vincular(intermedia, _origen, minutosDespues);

        (await BuscarAsync()).Should().Be(_origen.Id);
    }

    private async Task<Guid?> BuscarAsync()
    {
        var hallada = await new DestinoDeVinculacion(_conversaciones, _comunicaciones).BuscarAsync(_origen.Id, _origen.TenantId, default);
        hallada!.Version.Should().Be(_conversaciones.Conversaciones.Single(c => c.Id == hallada.ConversacionId).Version);
        return hallada.ConversacionId;
    }

    private Conversacion Hilo()
    {
        var hilo = new Conversacion("Hilo", _titular);
        _conversaciones.Agregar(hilo);
        return hilo;
    }

    private void Vincular(Conversacion origen, Conversacion destino, int minutos)
    {
        _conversaciones.Absorbidas.Add(origen.Id);
        _comunicaciones.ListaEventosConversacion.Add(
            new(destino.Id, TipoEventoConversacion.ConversacionVinculada, origen.Id, Inicio.AddMinutes(minutos)));
    }
}