using System.Text.Json;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Infrastructure.Inbound.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;

namespace CaeManager.Web.Tests;

public class ProteccionLoteInboundTests
{
    private readonly IDataProtectionProvider _proveedor = new EphemeralDataProtectionProvider();
    private readonly AperturaLoteInbound _apertura = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), new string('a', 64));
    private readonly ProteccionLoteInbound _proteccion;

    public ProteccionLoteInboundTests() => _proteccion = new ProteccionLoteInbound(_proveedor);

    [Fact]
    public void La_apertura_conserva_los_datos_y_caduca_a_los_quince_minutos()
    {
        var inicio = DateTimeOffset.UtcNow;
        var comprobante = _proteccion.Proteger(_apertura);
        var fin = DateTimeOffset.UtcNow;

        _proteccion.LeerApertura(comprobante).Should().Be(_apertura);
        _proveedor.CreateProtector("Inbound.Lote.Apertura.v1").ToTimeLimitedDataProtector()
            .Unprotect(comprobante, out var caducidad);
        caducidad.Should().BeOnOrAfter(inicio.AddMinutes(15)).And.BeOnOrBefore(fin.AddMinutes(15));
    }

    [Fact]
    public void Una_apertura_manipulada_no_vale()
    {
        var comprobante = _proteccion.Proteger(_apertura).ToCharArray();
        var medio = comprobante.Length / 2;
        comprobante[medio] = comprobante[medio] == 'A' ? 'B' : 'A';

        _proteccion.LeerApertura(new string(comprobante)).Should().BeNull();
    }

    [Fact]
    public void Una_apertura_caducada_se_descarta_sin_lanzar_una_excepcion()
    {
        var caducado = _proveedor.CreateProtector("Inbound.Lote.Apertura.v1").ToTimeLimitedDataProtector()
            .Protect(JsonSerializer.Serialize(_apertura), DateTimeOffset.UtcNow.AddMinutes(-1));

        _proteccion.LeerApertura(caducado).Should().BeNull();
    }

    [Fact]
    public void Una_apertura_de_mas_de_4096_caracteres_se_descarta_aunque_sea_autentica()
    {
        var largo = _proteccion.Proteger(_apertura with { Huella = new string('a', 4096) });

        largo.Length.Should().BeGreaterThan(4096);
        _proteccion.LeerApertura(largo).Should().BeNull();
    }

    [Fact]
    public void Los_comprobantes_de_apertura_y_deshacer_no_son_intercambiables()
    {
        var conjunto = new ConjuntoVeredictosInbound(_apertura.UsuarioId, Guid.NewGuid(), [Guid.NewGuid()]);
        var deshacer = _proteccion.Proteger(conjunto);
        var aperturaConOtroProposito = _proveedor.CreateProtector("Inbound.Lote.Deshacer.v1").ToTimeLimitedDataProtector()
            .Protect(JsonSerializer.Serialize(_apertura), TimeSpan.FromMinutes(15));

        _proteccion.LeerConjunto(deshacer).Should().BeEquivalentTo(conjunto);
        _proteccion.LeerApertura(aperturaConOtroProposito).Should().BeNull();
        _proteccion.LeerApertura(deshacer).Should().BeNull();
        _proteccion.LeerConjunto(_proteccion.Proteger(_apertura)).Should().BeNull();
    }
}
