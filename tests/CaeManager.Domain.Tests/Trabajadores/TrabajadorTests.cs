using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Trabajadores;

public class TrabajadorTests
{
    [Fact]
    public void Crea_un_trabajador_de_empresa_valido_y_normaliza_el_dni_a_mayusculas()
    {
        var trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Alvaro", "Sanchez Martin", "77189989b");

        trabajador.Dni.Should().Be("77189989B");
        trabajador.NombreCompleto.Should().Be("Alvaro Sanchez Martin");
        trabajador.EmpresaId.Should().NotBeNull();
        trabajador.SubcontrataId.Should().BeNull();
        trabajador.EsDeSubcontrata.Should().BeFalse();
    }

    [Fact]
    public void Crea_un_trabajador_de_subcontrata_valido()
    {
        var trabajador = Trabajador.DeSubcontrata(Guid.NewGuid(), "Alvaro", "Sanchez Martin", "77189989b");

        trabajador.SubcontrataId.Should().NotBeNull();
        trabajador.EmpresaId.Should().BeNull();
        trabajador.EsDeSubcontrata.Should().BeTrue();
    }

    [Theory]
    [InlineData("77189989A")] // formato de DNI, dígito de control incorrecto
    [InlineData("X1234567A")] // formato de NIE, dígito de control incorrecto
    [InlineData("ABCD")] // demasiado corto para ser un documento real
    public void Rechaza_un_documento_con_digito_de_control_invalido_o_demasiado_corto(string dniInvalido)
    {
        var accion = () => Trabajador.DeEmpresa(Guid.NewGuid(), "Alvaro", "Sanchez Martin", dniInvalido);

        accion.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("X1234567L")] // NIE válido — extranjero residente
    [InlineData("AAA123456")] // número de soporte TIE
    [InlineData("123456789")] // pasaporte extranjero numérico — sin formato español, se acepta
    public void Acepta_documentos_de_identidad_no_espanoles_o_sin_formato_de_dni(string documentoValido)
    {
        var trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Alvaro", "Sanchez Martin", documentoValido);

        trabajador.Dni.Should().Be(documentoValido);
    }

    [Fact]
    public void Requiere_una_empresa_valida()
    {
        var accion = () => Trabajador.DeEmpresa(Guid.Empty, "Alvaro", "Sanchez Martin", "77189989B");

        accion.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Requiere_una_subcontrata_valida()
    {
        var accion = () => Trabajador.DeSubcontrata(Guid.Empty, "Alvaro", "Sanchez Martin", "77189989B");

        accion.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Crea_un_trabajador_con_puesto_y_lo_recorta()
    {
        var trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Alvaro", "Sanchez Martin", "77189989B", puesto: "  Soldador  ");

        trabajador.Puesto.Should().Be("Soldador");
    }

    [Fact]
    public void El_puesto_es_opcional()
    {
        var trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Alvaro", "Sanchez Martin", "77189989B");

        trabajador.Puesto.Should().BeNull();
    }

    [Fact]
    public void Rechaza_un_puesto_que_supera_la_longitud_maxima()
    {
        var puestoDemasiadoLargo = new string('A', Trabajador.LongitudMaximaPuesto + 1);

        var accion = () => Trabajador.DeEmpresa(Guid.NewGuid(), "Alvaro", "Sanchez Martin", "77189989B", puesto: puestoDemasiadoLargo);

        accion.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Actualizar_cambia_el_puesto()
    {
        var trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Alvaro", "Sanchez Martin", "77189989B", puesto: "Soldador");

        trabajador.Actualizar("Alvaro", "Sanchez Martin", null, null, null, null, puesto: "Administrativo");

        trabajador.Puesto.Should().Be("Administrativo");
    }

    [Fact]
    public void Anonimizar_borra_el_puesto()
    {
        var trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Alvaro", "Sanchez Martin", "77189989B", puesto: "Soldador");

        trabajador.Anonimizar(DateTime.UtcNow);

        trabajador.Puesto.Should().BeNull();
    }

    [Fact]
    public void Anonimizar_deja_el_dni_null_no_cadena_vacia()
    {
        // Auditoría Módulo 5, hallazgo crítico 9/9: con Dni='' el índice
        // único (TenantId, Dni) bloqueaba anonimizar un segundo trabajador
        // del mismo tenant. Con null y el índice filtrado a "IS NOT NULL",
        // ninguno de los dos choca.
        var trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Alvaro", "Sanchez Martin", "77189989B");

        trabajador.Anonimizar(DateTime.UtcNow);

        trabajador.Dni.Should().BeNull();
    }

    /// <summary>Un dato no válido no deja al Trabajador a medio modificar: se valida todo antes de asignar.</summary>
    [Theory]
    [InlineData(Trabajador.LongitudMaximaApellidos + 1, 1, 1, 1)]
    [InlineData(1, Trabajador.LongitudMaximaEmail + 1, 1, 1)]
    [InlineData(1, 1, Trabajador.LongitudMaximaTelefono + 1, 1)]
    [InlineData(1, 1, 1, Trabajador.LongitudMaximaPuesto + 1)]
    public void Actualizar_con_un_campo_demasiado_largo_no_cambia_nada(int apellidos, int email, int telefono, int puesto)
    {
        var nacimiento = new DateOnly(1980, 1, 1);
        var trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Lucía", "Fernández", "99999999R", nacimiento, "actual@ejemplo.es");
        trabajador.Actualizar("Lucía", "Fernández", nacimiento, "actual@ejemplo.es", "Observaciones", "Alias", "600000000", "Soldadora");

        var actualizar = () => trabajador.Actualizar("Otro", new string('A', apellidos), new DateOnly(1990, 5, 5),
            new string('e', email), "Otras", "Otro alias", new string('6', telefono), new string('P', puesto));

        actualizar.Should().Throw<ArgumentException>();
        (trabajador.Nombre, trabajador.Apellidos, trabajador.FechaNacimiento, trabajador.Email).Should()
            .Be(("Lucía", "Fernández", nacimiento, "actual@ejemplo.es"));
        (trabajador.Observaciones, trabajador.Alias, trabajador.Telefono, trabajador.Puesto).Should()
            .Be(("Observaciones", "Alias", "600000000", "Soldadora"));
    }
}
