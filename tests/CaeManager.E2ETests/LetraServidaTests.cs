using System.Text.RegularExpressions;
using Xunit;

namespace CaeManager.E2ETests;

/// <summary>
/// El HTML servido declara Inter y la precarga con la misma URL, y esa URL entrega la letra sin sesión. Mira la página
/// real porque Razor podría codificar las comillas de la regla o cambiar la URL, y eso no se ve en App.razor.
/// </summary>
[Collection("AppCollection")]
public class LetraServidaTests(WebAppFixture fixture)
{
    [Fact]
    public async Task La_pagina_declara_Inter_y_la_url_precargada_entrega_la_letra()
    {
        using var cliente = new HttpClient();
        var html = await cliente.GetStringAsync($"{fixture.BaseUrl}/cuenta/iniciar-sesion");

        var precarga = Regex.Match(html, "<link rel=\"preload\" href=\"([^\"]+\\.woff2)\" as=\"font\"");
        Assert.True(precarga.Success, "la página no precarga la letra");
        var regla = Regex.Match(html, @"@font-face\s*\{\s*font-family: 'Inter';\s*src: url\('([^']+)'\)");
        Assert.True(regla.Success, "la página no declara Inter, o Razor ha codificado la regla");
        Assert.Equal(precarga.Groups[1].Value, regla.Groups[1].Value);

        var letra = await cliente.GetByteArrayAsync(new Uri(new Uri($"{fixture.BaseUrl}/"), regla.Groups[1].Value));
        Assert.Equal("wOF2"u8.ToArray(), letra[..4]);
    }
}
