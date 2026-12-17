using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.ConsentimientoLectura;

public sealed class PropuestaSubcontratacionTecTests
{
    private static readonly DateTime Ahora = new(2026, 12, 17, 23, 30, 0, DateTimeKind.Utc);
    private readonly Empresa _propia = new("Montajes", "B10380194");
    private readonly Empresa _propuesta = Empresa.CrearComoContraparte("Instalaciones", "B10380210");
    private readonly Guid _actor = Guid.NewGuid();

    private PropuestaSubcontratacionTec Proponer(Empresa? propuesta = null, string nombre = " Ana ",
        string correo = " ana@example.org ", DateOnly? inicio = null) =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), _propia, propuesta ?? _propuesta, nombre, correo,
            inicio ?? DiaDeNegocio.De(Ahora), _actor, Ahora);

    [Fact]
    public void La_propuesta_local_conserva_la_identificacion_original_y_protege_el_contacto_en_auditoria()
    {
        var solicitud = Proponer();
        _propuesta.Actualizar("Otra", "B10380202");
        solicitud.IdentificacionFiscal.Should().Be("B10380210");
        solicitud.EmpresaPropiaId.Should().Be(_propia.Id);
        solicitud.EmpresaPropuestaId.Should().Be(_propuesta.Id);
        solicitud.ContactoNombre.Should().Be("Ana");
        solicitud.ContactoCorreo.Should().Be("ana@example.org");
        ((IPropiedadesSensiblesAuditoria)solicitud).PropiedadesSensiblesAuditoria.Should()
            .BeEquivalentTo(["IdentificacionFiscal", "ContactoNombre", "ContactoCorreo"]);
        solicitud.RetiradaEnUtc.Should().BeNull();
        FluentActions.Invoking(() => solicitud.Retirar(_actor, Ahora.AddTicks(-1))).Should().Throw<InvalidOperationException>();
        solicitud.Retirar(_actor, Ahora.AddMinutes(2));
        solicitud.RetiradaPorUsuarioId.Should().Be(_actor);
        FluentActions.Invoking(() => solicitud.Retirar(_actor, Ahora.AddMinutes(3))).Should().Throw<InvalidOperationException>();
        solicitud.RetiradaEnUtc.Should().Be(Ahora.AddMinutes(2));
    }

    [Fact]
    public void No_admite_autocontratacion_ni_fecha_anterior_al_dia_de_Madrid()
    {
        FluentActions.Invoking(() => Proponer(_propia)).Should().Throw<InvalidOperationException>();
        var misma = Empresa.CrearComoContraparte("Misma", _propia.Cif!);
        FluentActions.Invoking(() => Proponer(misma)).Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => Proponer(inicio: new DateOnly(2026, 12, 17))).Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("", "ana@example.org")]
    [InlineData("Ana", "")]
    [InlineData("Ana", "ana@")]
    [InlineData("Ana", "ana@example.org\n")]
    [InlineData("Ana\tPérez", "ana@example.org")]
    public void Exige_contacto_completo_sin_caracteres_de_control(string nombre, string correo) =>
        FluentActions.Invoking(() => Proponer(nombre: nombre, correo: correo)).Should().Throw<ArgumentException>();
}
