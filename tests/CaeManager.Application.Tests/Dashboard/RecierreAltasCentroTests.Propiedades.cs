using CaeManager.Application.Centros;
using CaeManager.Application.Dashboard;
using CaeManager.Application.Facturacion;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Dashboard;
using FluentAssertions;

namespace CaeManager.Application.Tests.Dashboard;

public partial class RecierreAltasCentroTests
{
    [Theory]
    [InlineData(2, 3)]
    [InlineData(3, 2)]
    public async Task Tras_la_purga_el_orden_de_recierre_no_traslada_el_cobro_a_otro_Operador_CAE(
        int primero, int segundo)
    {
        var historia = new Historia();
        var id = historia.Crear(1, Inicio(1), ViaAltaCentro.Outbound);
        historia.Eliminar(id, Inicio(1).AddDays(1));
        await historia.CerrarAsync(1);
        var alta = Inicio(2).AddDays(1);
        historia.Restaurar(id, alta);
        historia.Usar(id, alta.AddHours(1));
        historia.Eliminar(id, alta.AddDays(1));
        await historia.CerrarAsync(2);
        historia.Restaurar(id, Inicio(3).AddDays(1));
        await historia.CerrarAsync(3);
        Comprobar();

        historia.PurgarAntesDe(Inicio(3));
        historia.Reabrir(2);
        historia.Reabrir(3);
        await historia.CerrarAsync(primero);
        var primerRecierre = historia.Altas(primero).Where(a => a.Cobrable).ToArray();
        await historia.CerrarAsync(segundo);
        Comprobar();
        if (primero == 3)
            primerRecierre.Should().BeEmpty();
        else
            primerRecierre.Should().ContainSingle().Which.AltaUtc.Should().Be(alta);

        void Comprobar()
        {
            var cobrables = Enumerable.Range(1, 3).SelectMany(historia.Altas).Where(a => a.Cobrable).ToList();
            cobrables.Should().ContainSingle().Which.CentroId.Should().Be(id);
            // Un alta con fecha de febrero guardada en la foto de marzo también sería un error.
            historia.Altas(2).Where(a => a.Cobrable).Select(a => a.AltaUtc).Should().Equal(alta);
            var febrero = ValoracionOperadorCae.EnTramos(cobrables, [new(Inicio(2), Inicio(3))])!;
            var marzo = ValoracionOperadorCae.EnTramos(cobrables, [new(Inicio(3), Inicio(4))])!;
            febrero.Select(a => a.AltaUtc).Should().Equal(alta);
            marzo.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task El_cobro_al_empezar_febrero_impide_duplicarlo_por_una_Visita_tardia_de_enero()
    {
        var historia = new Historia();
        var cobrado = historia.Crear(1, Inicio(1), ViaAltaCentro.Outbound);
        var pendiente = historia.Crear(2, Inicio(1), ViaAltaCentro.Outbound);
        historia.Eliminar(cobrado, Inicio(1).AddDays(2));
        historia.Eliminar(pendiente, Inicio(1).AddDays(2));
        await historia.CerrarAsync(1);
        historia.Restaurar(cobrado, Inicio(2));
        await historia.CerrarAsync(2);

        historia.Usar(cobrado, Inicio(1).AddDays(1));
        historia.Usar(pendiente, Inicio(1).AddDays(1));
        historia.Reabrir(1);
        await historia.CerrarAsync(1);

        var enero = historia.Altas(1);
        enero.Single(a => a.CentroId == cobrado).Motivo.Should().Be(MotivoAltaCentro.SinActividad);
        enero.Single(a => a.CentroId == pendiente).Motivo.Should().Be(MotivoAltaCentro.ConActividad);
        var febrero = historia.Altas(2).Single();
        febrero.CentroId.Should().Be(cobrado);
        febrero.AltaUtc.Should().Be(Inicio(2));
        febrero.Cobrable.Should().BeTrue();
    }

    [Fact]
    public async Task Al_leer_la_foto_se_incluye_el_alta_del_corte_pero_no_la_del_microsegundo_siguiente()
    {
        var historia = new Historia();
        var corte = Inicio(3).AddHours(12);
        var justo = historia.Crear(1, corte, ViaAltaCentro.Outbound);
        historia.Crear(2, corte.AddTicks(10), ViaAltaCentro.Outbound);
        await historia.CerrarAsync(3);
        var visible = historia.Altas(3).First().ClienteEmpresarialId;
        var lector = new AltasCentroConCierre(historia, historia, new MedicionInesperada());

        var foto = await lector.LeerAsync(Inicio(3), corte, [visible], default);

        foto!.Single().CentroId.Should().Be(justo);
    }

    private sealed class MedicionInesperada : IAltasCentroEnVivo
    {
        public Task<IReadOnlyList<AltaCentroDelMes>> MedirAltasAsync(DateTime inicio, DateTime corte,
            IReadOnlyList<Guid> clientesVisibles, CancellationToken ct) =>
            throw new InvalidOperationException("Un mes cerrado se lee de la foto.");
    }

    [Theory]
    [InlineData(30501)]
    [InlineData(30502)]
    [InlineData(30503)]
    [InlineData(30504)]
    public async Task Reabrir_meses_mientras_sigue_habiendo_altas_y_bajas_conserva_cada_cobro(int semilla)
    {
        var azar = new Random(semilla);
        var historia = new Historia();
        var vivos = new HashSet<Guid>();
        var centros = new List<Guid>();
        var devengos = new Dictionary<Guid, (int Mes, DateTime Alta)>();
        var cerrados = new List<int>();
        var pendientes = new List<int>();
        var tarifa = new TarifaOperadorCaeDto(historia.TenantId!.Value, ConceptoTarifaOperadorCae.CentroNuevo,
            7.35m, "EUR", true, Inicio(1));

        for (var mes = 1; mes <= 8; mes++)
        {
            // Dejar meses anteriores abiertos mientras se generan movimientos y se cierra el siguiente.
            if (cerrados.Count > 0)
            {
                var anterior = cerrados[azar.Next(cerrados.Count)];
                historia.Reabrir(anterior);
                cerrados.Remove(anterior);
                pendientes.Add(anterior);
            }

            var inicio = Inicio(mes);
            var fin = Inicio(mes + 1);
            var primeraAlta = new Dictionary<Guid, DateTime>();
            var conVisita = new HashSet<Guid>();
            // Dos altas simultáneas con el mismo nombre y Cliente empresarial. Solo una se usa.
            for (var i = 0; i < 2; i++)
            {
                var id = historia.Crear(centros.Count + 1, inicio, ViaAltaCentro.Outbound);
                centros.Add(id);
                primeraAlta.Add(id, inicio);
                if (i == 0)
                {
                    historia.Usar(id, inicio.AddTicks(10));
                    conVisita.Add(id);
                }
                historia.Eliminar(id, inicio.AddTicks(20));
            }

            foreach (var id in centros)
            {
                // Las altas nuevas de este mes quedan de baja hasta el siguiente.
                if (primeraAlta.ContainsKey(id)) continue;
                var pasos = azar.Next(1, 6);
                for (var paso = 0; paso < pasos; paso++)
                {
                    var fecha = paso == 0 ? inicio : inicio.AddHours(paso);
                    if (vivos.Remove(id))
                    {
                        historia.Eliminar(id, fecha);
                        continue;
                    }

                    historia.Restaurar(id, fecha);
                    vivos.Add(id);
                    primeraAlta.TryAdd(id, fecha);
                    if (azar.Next(3) == 0)
                    {
                        historia.Usar(id, fecha.AddMinutes(1));
                        conVisita.Add(id);
                    }
                }
            }

            // La última alta aún viva pertenece a este mes incluso si se elimina al empezar el siguiente.
            var ultima = fin.AddTicks(-10);
            var nuevo = historia.Crear(centros.Count + 1, ultima, ViaAltaCentro.Outbound);
            centros.Add(nuevo);
            vivos.Add(nuevo);
            primeraAlta.Add(nuevo, ultima);

            // El modelo solo usa los hechos generados. No consulta la ficha, los motivos ni las fotos.
            foreach (var (id, fecha) in primeraAlta)
                if (conVisita.Contains(id) || vivos.Contains(id))
                    devengos.TryAdd(id, (mes, fecha));

            await CerrarYComprobarAsync(mes);
            if (pendientes.Count >= 2)
            {
                var recierre = pendientes[azar.Next(pendientes.Count)];
                pendientes.Remove(recierre);
                await CerrarYComprobarAsync(recierre);
            }
        }

        foreach (var mes in pendientes)
            await CerrarYComprobarAsync(mes);
        cerrados.Order().Should().Equal(Enumerable.Range(1, 8));

        async Task CerrarYComprobarAsync(int mes)
        {
            await historia.CerrarAsync(mes);
            cerrados.Add(mes);
            var esperados = devengos.Where(p => p.Value.Mes == mes).OrderBy(p => p.Key)
                .Select(p => (Centro: (Guid?)p.Key, p.Value.Alta)).ToArray();
            var foto = FotoCierreMensual.Leer(historia.Foto(mes));
            var altas = foto.AltasParaCobro!;
            var contexto = $"semilla {semilla}, mes {mes}, meses pendientes [{string.Join(",", pendientes)}]";
            altas.Where(a => a.Cobrable).OrderBy(a => a.CentroId).Select(a => (Centro: a.CentroId, Alta: a.AltaUtc))
                .Should().Equal(esperados, contexto);
            var linea = ValoracionOperadorCae.Valorar(foto.Medicion, tarifa.PropietarioTenantId,
                [tarifa], Inicio(mes + 1).AddTicks(-10), altas).Single();
            linea.Unidades.Should().Be(esperados.Length, contexto);
            linea.Importe.Should().Be(esperados.Length * 7.35m, contexto);
        }
    }
}
