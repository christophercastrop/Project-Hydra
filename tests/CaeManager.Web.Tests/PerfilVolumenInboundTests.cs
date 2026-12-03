using CaeManager.Infrastructure.Persistence.Seed;
using FluentAssertions;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// El plan de la siembra de volumen de Inbound (V10) es puro y determinista: estos tests fijan su reparto (7 Tenants TEC, 300
/// Centros con Empresas contratistas repetidas, unos mil documentos pendientes de validar y evidencias Aceptadas y Rechazadas),
/// su coherencia interna (cada documento pertenece a un contrato con autorizaciÃ³n que incluye a su sujeto) y que sus generadores
/// no repiten identidades. La escritura de las filas y la medida de la cola y del evaluador sobre ellas son del test de
/// integraciÃ³n <c>InboundVolumenRendimientoBajoRuntimeTests</c>.
/// </summary>
public class PerfilVolumenInboundTests
{
    [Fact]
    public void Hay_trescientos_Centros_y_dos_contratos_en_cada_uno_salvo_el_Centro_mayor_que_los_tiene_con_las_siete_Empresas()
    {
        var porCentro = PerfilVolumenInbound.Contratos.GroupBy(c => c.Centro).ToDictionary(g => g.Key, g => g.ToList());

        porCentro.Keys.Should().BeEquivalentTo(Enumerable.Range(0, PerfilVolumenInbound.Centros));
        porCentro[PerfilVolumenInbound.CentroMayor].Select(c => c.Tec).Should().BeEquivalentTo(Enumerable.Range(0, 7));
        foreach (var (centro, contratos) in porCentro.Where(p => p.Key != PerfilVolumenInbound.CentroMayor))
            contratos.Select(c => c.Tec).Distinct().Should().HaveCount(2, $"el Centro {centro} tiene dos Empresas contratistas distintas");
        PerfilVolumenInbound.Contratos.Should().HaveCount(299 * 2 + 7);
        PerfilVolumenInbound.Contratos.Select(c => c.Indice).Should().Equal(Enumerable.Range(0, PerfilVolumenInbound.Contratos.Count));
    }

    [Fact]
    public void Las_Empresas_contratistas_se_repiten_entre_Centros()
    {
        var centrosPorTec = PerfilVolumenInbound.Contratos
            .GroupBy(c => c.Tec)
            .ToDictionary(g => g.Key, g => g.Select(c => c.Centro).Distinct().Count());

        centrosPorTec.Keys.Should().BeEquivalentTo(Enumerable.Range(0, PerfilVolumenInbound.TenantsTec));
        centrosPorTec.Values.Should().OnlyContain(n => n >= 60, "cada Empresa contratista estÃ¡ en muchos Centros del grupo");
    }

    [Fact]
    public void Quedan_unos_mil_documentos_pendientes_y_el_resto_Aceptados_o_Rechazados()
    {
        var porVeredicto = PerfilVolumenInbound.Documentos.GroupBy(d => d.Veredicto).ToDictionary(g => g.Key, g => g.Count());

        porVeredicto[PerfilVolumenInbound.Veredicto.Pendiente].Should().BeInRange(900, 1_100);
        porVeredicto[PerfilVolumenInbound.Veredicto.Aceptada].Should().BeGreaterThan(300);
        porVeredicto[PerfilVolumenInbound.Veredicto.Rechazada].Should().BeGreaterThan(50);
    }

    [Fact]
    public void El_Centro_mayor_tiene_cientos_de_Trabajadores_con_evidencia_y_ningun_documento_pendiente()
    {
        var delMayor = PerfilVolumenInbound.Documentos.Where(d => PerfilVolumenInbound.Contratos[d.Contrato].Centro == PerfilVolumenInbound.CentroMayor).ToList();

        delMayor.Should().NotBeEmpty().And.OnlyContain(d => d.Veredicto != PerfilVolumenInbound.Veredicto.Pendiente);
        delMayor.Where(d => d.Trabajador != null).Select(d => (d.Tec, d.Trabajador)).Distinct().Should().HaveCount(7 * 40);

        var trabajadoresPorCentro = PerfilVolumenInbound.Contratos
            .GroupBy(c => c.Centro)
            .ToDictionary(g => g.Key, g => g.Sum(c => c.Trabajadores.Count));
        trabajadoresPorCentro.OrderByDescending(p => p.Value).First().Key.Should().Be(PerfilVolumenInbound.CentroMayor);
        trabajadoresPorCentro.Where(p => p.Key != PerfilVolumenInbound.CentroMayor).Max(p => p.Value)
            .Should().BeLessThan(trabajadoresPorCentro[PerfilVolumenInbound.CentroMayor] / 10);
    }

    [Fact]
    public void Cada_documento_es_de_un_contrato_con_autorizacion_que_incluye_a_su_sujeto_y_no_se_repite()
    {
        foreach (var documento in PerfilVolumenInbound.Documentos)
        {
            var contrato = PerfilVolumenInbound.Contratos[documento.Contrato];
            contrato.ConAutorizacion.Should().BeTrue();
            documento.Tec.Should().Be(contrato.Tec);
            if (documento.Trabajador is { } trabajador)
            {
                contrato.Trabajadores.Should().Contain(trabajador);
                PerfilVolumenInbound.TiposDeTrabajador.Should().Contain(documento.Tipo);
            }
            else
            {
                contrato.IncluyeDocumentosEmpresa.Should().BeTrue();
                PerfilVolumenInbound.TiposDeEmpresa.Should().Contain(documento.Tipo);
            }
        }

        PerfilVolumenInbound.Documentos.Select(d => (d.Contrato, d.Trabajador, d.Tipo)).Should().OnlyHaveUniqueItems();
        PerfilVolumenInbound.Contratos.Where(c => !c.ConAutorizacion).Should().OnlyContain(c => c.Trabajadores.Count == 0 && !c.IncluyeDocumentosEmpresa);
        PerfilVolumenInbound.Contratos.Where(c => c.ConAutorizacion).Should().OnlyContain(c => c.Trabajadores.Distinct().Count() == c.Trabajadores.Count);
    }

    [Fact]
    public void El_plan_es_determinista_y_sus_generadores_no_repiten_identidades()
    {
        PerfilVolumenInbound.Contratos.Should().BeSameAs(PerfilVolumenInbound.Contratos);
        for (var centro = 0; centro < PerfilVolumenInbound.Centros; centro++)
            PerfilVolumenInbound.TecsDelCentro(centro).Should().Equal(PerfilVolumenInbound.TecsDelCentro(centro));

        var dnis = (from tec in Enumerable.Range(0, PerfilVolumenInbound.TenantsTec)
                    from trabajador in Enumerable.Range(0, PerfilVolumenInbound.TrabajadoresPorTec)
                    select DatosPruebaSeeder.GenerarDniValido(PerfilVolumenInbound.SemillaDni(tec, trabajador))).ToList();
        dnis.Should().OnlyHaveUniqueItems().And.HaveCount(7 * 40);

        var cifs = Enumerable.Range(0, PerfilVolumenInbound.TenantsTec)
            .Select(t => DatosPruebaSeeder.GenerarCifValido(PerfilVolumenInbound.SemillaCifEmpresa(t)))
            .Append(DatosPruebaSeeder.GenerarCifValido(PerfilVolumenInbound.SemillaCifClienteEmpresarial)).ToList();
        cifs.Should().OnlyHaveUniqueItems();

        var notas = PerfilVolumenInbound.Contratos.Select(c => PerfilVolumenInbound.NotasDelContrato(c.Indice)).ToList();
        notas.Should().OnlyHaveUniqueItems().And.OnlyContain(n => n.StartsWith(PerfilVolumenInbound.PrefijoDeNotas));
        Enumerable.Range(0, PerfilVolumenInbound.Centros).Select(PerfilVolumenInbound.CodigoDelCentro).Should().OnlyHaveUniqueItems();
        Enumerable.Range(0, PerfilVolumenInbound.Centros).Select(PerfilVolumenInbound.NombreDelCentro).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void La_emision_de_todo_documento_es_anterior_a_su_vencimiento()
    {
        foreach (var tipo in PerfilVolumenInbound.TiposDeTrabajador.Concat(PerfilVolumenInbound.TiposDeEmpresa))
            for (var semilla = 0; semilla < 50; semilla++)
                if (PerfilVolumenInbound.DiasDeVencimiento(tipo, semilla) is { } dias)
                    (-dias).Should().BeLessThan(PerfilVolumenInbound.MesesDeEmision(semilla) * 28, $"{tipo}, semilla {semilla}");

        PerfilVolumenInbound.DiasDeVencimiento(PerfilVolumenInbound.TipoEpi, 3).Should().BeNull();
    }

    [Fact]
    public void Los_nombres_de_los_Tenants_son_ocho_distintos_y_no_chocan_con_los_de_la_demo()
    {
        InboundVolumenSeeder.NombresTenants.Should().HaveCount(8).And.OnlyHaveUniqueItems();
        InboundVolumenSeeder.NombresTenants.Should().NotIntersectWith(InboundDemoSeeder.NombresTenants);
        InboundVolumenSeeder.NombresTenants.Should().OnlyContain(n => n.EndsWith("(Inbound volumen)"));
    }
}
