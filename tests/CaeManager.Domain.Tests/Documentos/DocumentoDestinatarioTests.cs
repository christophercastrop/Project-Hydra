using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Documentos;

/// <summary>
/// CA-17: el destinatario se fija en el alta, lo hereda la versión nueva y una sustitución no lo cambia. La barrera de la base la
/// prueba PostgreSQL en <c>LecturaInboundBajoRuntimeTests</c>.
/// </summary>
public class DocumentoDestinatarioTests
{
    private static readonly DateOnly Hoy = DiaDeNegocio.Hoy();
    private static readonly Guid Titular = Guid.NewGuid();
    private static readonly Guid Tipo = Guid.NewGuid();
    private static readonly Guid TenantTce = Guid.NewGuid();
    private static readonly Guid Centro = Guid.NewGuid();

    private static Documento DeTrabajador(DestinatarioDocumento? destinatario = null) =>
        Documento.DeTrabajador(Titular, Tipo, Hoy, VigenciaDocumento.NoCaduca, destinatario: destinatario);

    [Fact]
    public void Sin_destinatario_el_documento_es_general()
    {
        var documento = DeTrabajador();

        documento.Destinatario.Should().BeNull();
        documento.DestinatarioTenantTceId.Should().BeNull();
        documento.DestinatarioCentroTceId.Should().BeNull();
    }

    [Fact]
    public void El_destinatario_se_guarda_en_un_documento_de_Trabajador_y_de_Empresa()
    {
        var destinatario = new DestinatarioDocumento(TenantTce, Centro);

        foreach (var documento in new[]
                 {
                     DeTrabajador(destinatario),
                     Documento.DeEmpresa(Titular, Tipo, Hoy, VigenciaDocumento.NoCaduca, destinatario: destinatario)
                 })
        {
            documento.DestinatarioTenantTceId.Should().Be(TenantTce);
            documento.DestinatarioCentroTceId.Should().Be(Centro);
            documento.Destinatario.Should().Be(destinatario);
        }
    }

    [Fact]
    public void Un_destinatario_vacio_se_rechaza()
    {
        FluentActions.Invoking(() => new DestinatarioDocumento(Guid.Empty)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => new DestinatarioDocumento(TenantTce, Guid.Empty)).Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void La_version_nueva_hereda_el_destinatario_y_puede_sustituir(bool especifico, bool conCentro)
    {
        var destinatario = especifico ? new DestinatarioDocumento(TenantTce, conCentro ? Centro : null) : null;
        var anterior = DeTrabajador(destinatario);

        var nuevo = anterior.NuevoDelMismoTitular(Hoy, VigenciaDocumento.NoCaduca, null, null, AutorVersionDocumento.Desconocido);
        anterior.SustituirPor(nuevo, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);

        nuevo.Destinatario.Should().Be(destinatario);
        anterior.SustituidoPorDocumentoId.Should().Be(nuevo.Id);
    }

    [Fact]
    public void Un_Centro_sin_Tenant_TCE_no_se_publica_ni_se_renueva_como_general()
    {
        var incompleto = DeTrabajador();
        // Simula una materialización incoherente. El CHECK de PostgreSQL también impide persistirla.
        typeof(Documento).GetProperty(nameof(Documento.DestinatarioCentroTceId))!.SetValue(incompleto, Centro);
        var general = DeTrabajador();

        new[] { incompleto, general }.AsQueryable().Operativos().Should().Equal(general);
        FluentActions.Invoking(() => incompleto.NuevoDelMismoTitular(
            Hoy, VigenciaDocumento.NoCaduca, null, null, AutorVersionDocumento.Desconocido))
            .Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => incompleto.SustituirPor(general, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow))
            .Should().Throw<InvalidOperationException>();
        incompleto.EstaSustituido.Should().BeFalse();
    }

    [Fact]
    public void La_renovacion_de_Empresa_conserva_el_Centro_y_no_admite_otro_del_mismo_Tenant_TCE()
    {
        var destino = new DestinatarioDocumento(TenantTce, Centro);
        var original = Documento.DeEmpresa(Titular, Tipo, Hoy, VigenciaDocumento.NoCaduca, destinatario: destino);
        var otro = Documento.DeEmpresa(Titular, Tipo, Hoy, VigenciaDocumento.NoCaduca,
            destinatario: new DestinatarioDocumento(TenantTce, Guid.NewGuid()));

        FluentActions.Invoking(() => original.SustituirPor(otro, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow))
            .Should().Throw<ArgumentException>();
        var nuevo = original.NuevoDelMismoTitular(Hoy, VigenciaDocumento.NoCaduca, null, null, AutorVersionDocumento.Desconocido);
        original.SustituirPor(nuevo, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);

        nuevo.Destinatario.Should().Be(destino);
        original.SustituidoPorDocumentoId.Should().Be(nuevo.Id);
    }

    [Fact]
    public void Un_documento_no_sustituye_a_otro_con_distinto_destinatario()
    {
        var general = DeTrabajador();
        var delTenant = DeTrabajador(new DestinatarioDocumento(TenantTce));
        var delCentro = DeTrabajador(new DestinatarioDocumento(TenantTce, Centro));
        var deOtro = DeTrabajador(new DestinatarioDocumento(Guid.NewGuid()));
        Documento[] todos = [general, delTenant, delCentro, deOtro];

        foreach (var anterior in todos)
            foreach (var nuevo in todos.Where(d => d != anterior))
            {
                FluentActions.Invoking(() => anterior.SustituirPor(nuevo, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow))
                    .Should().Throw<ArgumentException>().WithMessage("*mismo destinatario*");
                anterior.EstaSustituido.Should().BeFalse();
            }
    }
}
