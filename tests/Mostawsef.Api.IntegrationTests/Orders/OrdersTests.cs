using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Mostawsef.Api.IntegrationTests.Infrastructure;
using Mostawsef.Application.Interfaces;
using Mostawsef.Contracts.Common;
using Mostawsef.Contracts.Dashboards;
using Mostawsef.Contracts.LabTests;
using Mostawsef.Contracts.Logs;
using Mostawsef.Contracts.Orders;
using Mostawsef.Contracts.Patients;
using Mostawsef.Contracts.Settings;
using Mostawsef.Domain.Entities;
using Mostawsef.Infrastructure.Persistence.Context;

namespace Mostawsef.Api.IntegrationTests.Orders;

[Collection(ApiCollection.Name)]
public class OrdersTests(ApiFactory factory)
{
    private const string Url = "api/orders";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_order_for_an_existing_patient_copies_the_patient_and_the_lab_costs()
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);
        var patient = await CreatePatientAsync(admin);
        var cbc = await CreateTestAsync(admin, labCost: 9000);
        var sugar = await CreateTestAsync(admin, labCost: 2000);
        var currency = (await admin.GetJsonAsync<ClinicSettingsDto>("api/clinic-settings")).CurrencyCode;

        var response = await admin.PostAsJsonAsync(Url, new CreateOrderRequest
        {
            PatientId = patient.Id,
            Items = [new() { LabTestId = cbc.Id }, new() { LabTestId = sugar.Id }],
            Addon = 3000,
        }, Ct);
        var order = await response.Content.ReadFromJsonAsync<OrderDetailsDto>(Ct);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.EndsWith($"{Url}/{order!.Id}", response.Headers.Location!.ToString());
        Assert.Matches(@"^ORD-\d{6,}$", order.Number);
        Assert.Equal((patient.Id, patient.FullName, patient.Phone), (order.PatientId, order.PatientName, order.PatientPhone));
        Assert.Equal((OrderStatuses.Pending, currency, 14000L, 0L, 14000L, 3000L),
            (order.Status, order.Currency, order.Total, order.Paid, order.Balance, order.Addon));
        Assert.Equal(TestUsers.Admin.Username, order.CreatedBy);
        Assert.Equal(
            [new OrderItemDto(cbc.Id, cbc.Code, cbc.Name, 9000), new OrderItemDto(sugar.Id, sugar.Code, sugar.Name, 2000)],
            order.Items);
        Assert.Equal(order, await admin.GetJsonAsync<OrderDetailsDto>($"{Url}/{order.Id}") with { CreatedAt = order.CreatedAt, Items = order.Items, Payments = order.Payments });

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var labPrices = await db.OrderItems
            .Where(i => i.OrderId == order.Id).OrderByDescending(i => i.LabPrice).Select(i => i.LabPrice).ToListAsync(Ct);
        Assert.Equal([9000L, 2000L], labPrices);
        var saved = await db.Orders.Where(o => o.Id == order.Id).Select(o => new { o.Total, o.Addon }).SingleAsync(Ct);
        Assert.Equal((14000L, 3000L), (saved.Total, saved.Addon));
    }

    [Theory]
    [InlineData(2500, "PartiallyPaid", 7500)]
    [InlineData(10000, "Paid", 0)]
    public async Task The_first_payment_sets_the_status_and_the_balance(long amount, string status, long balance)
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);
        var patient = await CreatePatientAsync(admin);
        var test = await CreateTestAsync(admin, labCost: 0);

        var order = await CreateOrderAsync(admin, new CreateOrderRequest
        {
            PatientId = patient.Id,
            Items = [new() { LabTestId = test.Id }],
            Addon = 10000,
            FirstPayment = new() { Amount = amount, Method = PaymentMethods.Card, Notes = " Visa " },
        });

        Assert.Equal((status, amount, balance, 10000L), (order.Status, order.Paid, order.Balance, order.Addon));
        var listed = (await admin.GetJsonAsync<PagedResult<OrderListItemDto>>($"{Url}?search={order.Number}")).Items.Single();
        Assert.Equal((1, 10000L, amount, status), (listed.TestsCount, listed.Total, listed.Paid, listed.Status));

        var reloaded = await admin.GetJsonAsync<OrderDetailsDto>($"{Url}/{order.Id}");
        Assert.Equal((status, amount, balance, 10000L, 1), (reloaded.Status, reloaded.Paid, reloaded.Balance, reloaded.Addon, reloaded.Items.Count));
        Assert.Equal(test.Code, reloaded.Items[0].Code);
        Assert.Equal(
            [(PaymentTypes.Payment, PaymentMethods.Card, amount, "Visa")],
            reloaded.Payments.Select(p => (p.Type, p.Method, p.Amount, p.Notes)).ToList());
        Assert.Equal(order.Payments.Select(p => p.Amount), reloaded.Payments.Select(p => p.Amount));
    }

    /// <summary>The list row keeps copies (patient, counts, totals) so the list needs no joins: they must agree with the details.</summary>
    [Fact]
    public async Task The_list_row_agrees_with_the_order_details_on_every_copied_value()
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);
        var patient = await CreatePatientAsync(admin, phone: "01234567890");
        var first = await CreateTestAsync(admin, labCost: 1500);
        var second = await CreateTestAsync(admin, labCost: 2500);
        var third = await CreateTestAsync(admin, labCost: 500);

        var order = await CreateOrderAsync(admin, new CreateOrderRequest
        {
            PatientId = patient.Id,
            Items = [new() { LabTestId = first.Id }, new() { LabTestId = second.Id }, new() { LabTestId = third.Id }],
            Addon = 3000,
            FirstPayment = new() { Amount = 1000, Method = PaymentMethods.Cash },
        });

        var listed = (await admin.GetJsonAsync<PagedResult<OrderListItemDto>>($"{Url}?search={order.Number}")).Items.Single();
        var details = await admin.GetJsonAsync<OrderDetailsDto>($"{Url}/{order.Id}");

        Assert.Equal(
            (details.Number, details.PatientName, details.PatientPhone, details.Items.Count, details.Total, details.Paid, details.Status, details.Currency),
            (listed.Number, listed.PatientName, listed.PatientPhone, listed.TestsCount, listed.Total, listed.Paid, listed.Status, listed.Currency));
        Assert.Equal((7500L, 3000L), (details.Total, details.Addon));
        Assert.Equal(first.LabCost + second.LabCost + third.LabCost, details.Items.Sum(i => i.LabCost));
    }

    [Fact]
    public async Task Order_details_are_read_in_one_statement()
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);
        var patient = await CreatePatientAsync(admin);
        var test = await CreateTestAsync(admin, labCost: 0);
        var order = await CreateOrderAsync(admin, new CreateOrderRequest
        {
            PatientId = patient.Id,
            Items = [new() { LabTestId = test.Id }],
        });

        factory.Sql.Clear();
        await admin.GetJsonAsync<OrderDetailsDto>($"{Url}/{order.Id}");

        Assert.Single(factory.Sql.Queries, q => q.Contains("FROM orders", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Order_item_labels_keep_the_name_from_order_time_after_a_rename()
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);
        var patient = await CreatePatientAsync(admin);
        var test = await CreateTestAsync(admin, labCost: 4000);
        var order = await CreateOrderAsync(admin, new CreateOrderRequest
        {
            PatientId = patient.Id,
            Items = [new() { LabTestId = test.Id }],
        });

        var renamed = await admin.PutAsJsonAsync($"api/lab-tests/{test.Id}", new UpdateLabTestRequest
        {
            Code = test.Code,
            Name = $"Renamed {test.Code}",
            LabCost = 11000,
            IsActive = true,
            Version = test.Version,
        }, Ct);
        renamed.EnsureSuccessStatusCode();

        var details = await admin.GetJsonAsync<OrderDetailsDto>($"{Url}/{order.Id}");
        var item = Assert.Single(details.Items);
        Assert.Equal((test.Code, test.Name, 4000L), (item.Code, item.Name, item.LabCost));
        Assert.Equal(4000L, details.Total);
    }

    [Fact]
    public async Task A_new_patient_is_created_with_the_order_and_both_actions_are_logged()
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);
        var test = await CreateTestAsync(admin, labCost: 0);
        var name = $"New Patient {Guid.NewGuid():N}";

        var order = await CreateOrderAsync(admin, new CreateOrderRequest
        {
            NewPatient = new() { FullName = $"  {name} ", Phone = " ٠١٠ ١٢٣ ", Gender = Genders.Female, Notes = "Diabetic" },
            Items = [new() { LabTestId = test.Id }],
        });

        var patient = await admin.GetJsonAsync<PatientDto>($"api/patients/{order.PatientId}");
        Assert.Equal((name, "010 123"), (patient.FullName, patient.Phone));
        Assert.Equal((name, "010 123"), (order.PatientName, order.PatientPhone));

        var super = await factory.CreateClientAsAsync(TestUsers.Super);
        var logged = new List<string>();
        var items = new List<ActivityLogListItemDto>();
        foreach (var action in new[] { "orders.created", "patients.created" })
        {
            items.AddRange((await super.GetJsonAsync<CursorPage<ActivityLogListItemDto>>($"api/activity-logs?search={action}&pageSize=20")).Items);
        }

        foreach (var item in items)
        {
            var details = await super.GetJsonAsync<ActivityLogDto>($"api/activity-logs/{item.Id}");
            if (details.EntityId == order.Id.ToString() || details.EntityId == order.PatientId.ToString())
            {
                logged.Add(details.Action);
                Assert.DoesNotContain("Diabetic", details.Details ?? string.Empty);
            }
        }

        Assert.Equal(["orders.created", "patients.created"], logged.Order().ToArray());
    }

    [Fact]
    public async Task Editing_the_patient_later_does_not_change_the_order()
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);
        var patient = await CreatePatientAsync(admin);
        var order = await CreateOrderAsync(admin, ForPatient(patient.Id, (await CreateTestAsync(admin)).Id));

        (await admin.PutAsJsonAsync($"api/patients/{patient.Id}", new UpdatePatientRequest
        {
            FullName = "Renamed", Phone = "0999", Gender = Genders.Male, Version = patient.Version,
        }, Ct)).EnsureSuccessStatusCode();

        var reread = await admin.GetJsonAsync<OrderDetailsDto>($"{Url}/{order.Id}");
        Assert.Equal((patient.FullName, patient.Phone), (reread.PatientName, reread.PatientPhone));
    }

    [Fact]
    public async Task Invalid_input_returns_400_with_an_error_code_per_field()
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);

        var problem = await ProblemResponse.ReadAsync(await admin.PostAsJsonAsync(Url, new CreateOrderRequest
        {
            NewPatient = new() { FullName = " ", Phone = "call me", Gender = "Other" },
            Items = [new() { LabTestId = null }],
            Addon = -1,
            FirstPayment = new() { Amount = 0, Method = "Cheque", Notes = new string('n', 501) },
        }, Ct));

        Assert.Equal(HttpStatusCode.BadRequest, problem.Status);
        Assert.Equal([ErrorCodes.Required], problem.Errors["NewPatient.FullName"]);
        Assert.Equal([ErrorCodes.Invalid], problem.Errors["NewPatient.Phone"]);
        Assert.Equal([ErrorCodes.Invalid], problem.Errors["NewPatient.Gender"]);
        Assert.Equal([ErrorCodes.Required], problem.Errors["Items[0].LabTestId"]);
        Assert.Equal([$"range|0|{OrderRules.MaxAddon}"], problem.Errors["Addon"]);
        Assert.Equal([$"range|1|{OrderRules.MaxPaymentAmount}"], problem.Errors["FirstPayment.Amount"]);
        Assert.Equal([ErrorCodes.Invalid], problem.Errors["FirstPayment.Method"]);
        Assert.Equal([$"max_length|{OrderRules.PaymentNotesMaxLength}"], problem.Errors["FirstPayment.Notes"]);
    }

    [Fact]
    public async Task An_order_without_tests_returns_400()
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);
        var patient = await CreatePatientAsync(admin);

        var problem = await ProblemResponse.ReadAsync(await admin.PostAsJsonAsync(Url, new CreateOrderRequest { PatientId = patient.Id }, Ct));

        Assert.Equal([ErrorCodes.Required], problem.Errors["Items"]);
    }

    [Fact]
    public async Task An_order_with_too_many_tests_returns_400()
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);
        var patient = await CreatePatientAsync(admin);
        var items = Enumerable.Range(0, OrderRules.MaxItems + 1)
            .Select(_ => new CreateOrderItemRequest { LabTestId = Guid.NewGuid() })
            .ToList();

        var problem = await ProblemResponse.ReadAsync(await admin.PostAsJsonAsync(
            Url, new CreateOrderRequest { PatientId = patient.Id, Items = items }, Ct));

        Assert.Equal(HttpStatusCode.BadRequest, problem.Status);
        Assert.Equal([$"max_length|{OrderRules.MaxItems}"], problem.Errors["Items"]);
    }

    [Theory]
    [InlineData(false, ErrorCodes.Required)]
    [InlineData(true, ErrorCodes.Invalid)]
    public async Task The_patient_must_be_either_existing_or_new(bool both, string code)
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);
        var test = await CreateTestAsync(admin, labCost: 0);
        var patient = await CreatePatientAsync(admin);

        var problem = await ProblemResponse.ReadAsync(await admin.PostAsJsonAsync(Url, new CreateOrderRequest
        {
            PatientId = both ? patient.Id : null,
            NewPatient = both ? NewPatient() : null,
            Items = [new() { LabTestId = test.Id }],
        }, Ct));

        Assert.Equal(HttpStatusCode.BadRequest, problem.Status);
        Assert.Equal([code], problem.Errors["PatientId"]);
    }

    [Fact]
    public async Task A_deleted_or_unknown_patient_returns_400_not_found()
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);
        var test = await CreateTestAsync(admin, labCost: 0);
        var deleted = await CreatePatientAsync(admin);
        (await admin.DeleteAsync($"api/patients/{deleted.Id}", Ct)).EnsureSuccessStatusCode();

        foreach (var id in new[] { deleted.Id, Guid.NewGuid() })
        {
            var problem = await ProblemResponse.ReadAsync(await admin.PostAsJsonAsync(Url, ForPatient(id, test.Id), Ct));

            Assert.Equal(HttpStatusCode.BadRequest, problem.Status);
            Assert.Equal([ErrorCodes.NotFound], problem.Errors["PatientId"]);
        }
    }

    [Fact]
    public async Task Unknown_inactive_and_repeated_tests_are_refused_on_their_item()
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);
        var patient = await CreatePatientAsync(admin);
        var active = await CreateTestAsync(admin);
        var inactive = await CreateTestAsync(admin, isActive: false);

        async Task<string[]> SecondItemErrorAsync(Guid secondTestId) =>
            (await ProblemResponse.ReadAsync(await admin.PostAsJsonAsync(Url, new CreateOrderRequest
            {
                PatientId = patient.Id,
                Items = [new() { LabTestId = active.Id }, new() { LabTestId = secondTestId }],
            }, Ct))).Errors["Items[1].LabTestId"];

        Assert.Equal([ErrorCodes.NotFound], await SecondItemErrorAsync(Guid.NewGuid()));
        Assert.Equal([ErrorCodes.Inactive], await SecondItemErrorAsync(inactive.Id));
        Assert.Equal([ErrorCodes.Duplicate], await SecondItemErrorAsync(active.Id));
    }

    [Fact]
    public async Task A_first_payment_over_the_total_returns_400()
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);
        var patient = await CreatePatientAsync(admin);
        var test = await CreateTestAsync(admin, labCost: 0);

        var problem = await ProblemResponse.ReadAsync(await admin.PostAsJsonAsync(Url, ForPatient(patient.Id, test.Id) with
        {
            FirstPayment = new() { Amount = 10001, Method = PaymentMethods.Cash },
        }, Ct));

        Assert.Equal(HttpStatusCode.BadRequest, problem.Status);
        Assert.Equal([ErrorCodes.ExceedsTotal], problem.Errors["FirstPayment.Amount"]);
    }

    [Fact]
    public async Task A_first_payment_may_cover_the_whole_total()
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);
        var patient = await CreatePatientAsync(admin);
        var test = await CreateTestAsync(admin, labCost: 0);

        var order = await CreateOrderAsync(admin, new CreateOrderRequest
        {
            PatientId = patient.Id,
            Items = [new() { LabTestId = test.Id }],
            Addon = 4500,
            FirstPayment = new() { Amount = 4500, Method = PaymentMethods.Cash },
        });

        Assert.Equal((OrderStatuses.Paid, 4500L, 0L), (order.Status, order.Paid, order.Balance));

        var over = await ProblemResponse.ReadAsync(await admin.PostAsJsonAsync(Url, new CreateOrderRequest
        {
            PatientId = patient.Id,
            Items = [new() { LabTestId = test.Id }],
            Addon = 4500,
            FirstPayment = new() { Amount = 4501, Method = PaymentMethods.Cash },
        }, Ct));

        Assert.Equal([ErrorCodes.ExceedsTotal], over.Errors["FirstPayment.Amount"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_refused_order_saves_nothing_not_even_the_new_patient(bool inactiveTest)
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);
        var test = await CreateTestAsync(admin, isActive: !inactiveTest);
        var request = new CreateOrderRequest
        {
            NewPatient = NewPatient(),
            Items = [new() { LabTestId = test.Id }],
            Addon = 1000,
            FirstPayment = inactiveTest ? null : new() { Amount = 5000, Method = PaymentMethods.Cash },
        };
        var ordersBefore = await CountOrdersAsync();

        var response = await admin.PostAsJsonAsync(Url, request, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, await CountPatientsNamedAsync(request.NewPatient!.FullName));
        Assert.Equal(ordersBefore, await CountOrdersAsync());
    }

    [Fact]
    public async Task A_failure_while_saving_rolls_back_the_new_patient_too()
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);
        var test = await CreateTestAsync(admin, labCost: 0);
        var patient = await CreatePatientAsync(admin);
        var taken = await CreateOrderAsync(admin, ForPatient(patient.Id, test.Id));
        var takenNumber = long.Parse(taken.Number["ORD-".Length..], System.Globalization.CultureInfo.InvariantCulture);

        // Hands out a number that is already used, so the order insert fails on its unique index after the patient insert.
        using var broken = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton<INumberSequence>(new FixedNumber(takenNumber))));
        var client = broken.CreateClient();
        client.WithBearer((await factory.CreateClient().OpenClinicSessionAsync()).AccessToken);
        var request = new CreateOrderRequest { NewPatient = NewPatient(), Items = [new() { LabTestId = test.Id }] };

        var response = await client.PostAsJsonAsync(Url, request, Ct);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(0, await CountPatientsNamedAsync(request.NewPatient!.FullName));
    }

    [Fact]
    public async Task Without_a_token_returns_401()
    {
        var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(Url, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync($"{Url}/{Guid.NewGuid()}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync(Url, new { }, Ct)).StatusCode);
    }

    [Theory]
    [InlineData("GET", Url)]
    [InlineData("GET", Url + "/{id}")]
    [InlineData("POST", Url)]
    public async Task Super_gets_403_on_every_order_endpoint(string method, string url)
    {
        var super = await factory.CreateClientAsAsync(TestUsers.Super);
        var request = new HttpRequestMessage(new HttpMethod(method), url.Replace("{id}", Guid.NewGuid().ToString()))
        {
            Content = method == "POST" ? JsonContent.Create(new { }) : null,
        };

        Assert.Equal(HttpStatusCode.Forbidden, (await super.SendAsync(request, Ct)).StatusCode);
    }

    [Fact]
    public async Task The_list_can_be_filtered_by_status_and_rejects_an_unknown_one()
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);
        var token = $"Statusfilter{Guid.NewGuid():N}";
        var patient = await CreatePatientAsync(admin, fullName: token);
        var test = await CreateTestAsync(admin, labCost: 0);
        var unpaid = await CreateOrderAsync(admin, ForPatient(patient.Id, test.Id));
        var partly = await CreateOrderAsync(admin, ForPatient(patient.Id, test.Id) with { FirstPayment = new() { Amount = 100, Method = PaymentMethods.Cash } });
        var paid = await CreateOrderAsync(admin, ForPatient(patient.Id, test.Id) with { FirstPayment = new() { Amount = 10000, Method = PaymentMethods.Cash } });

        async Task<List<string>> NumbersAsync(string status) =>
            (await admin.GetJsonAsync<PagedResult<OrderListItemDto>>($"{Url}?search={token}&status={status}"))
            .Items.Select(o => o.Number).Order().ToList();

        Assert.Equal([unpaid.Number], await NumbersAsync(OrderStatuses.Pending));
        Assert.Equal([partly.Number], await NumbersAsync(OrderStatuses.PartiallyPaid));
        Assert.Equal([paid.Number], await NumbersAsync(OrderStatuses.Paid));
        Assert.Empty(await NumbersAsync(OrderStatuses.Cancelled));
        Assert.Equal(3, (await admin.GetJsonAsync<PagedResult<OrderListItemDto>>($"{Url}?search={token}")).Items.Count);

        var problem = await ProblemResponse.ReadAsync(await admin.GetAsync($"{Url}?status=Gold", Ct));
        Assert.Equal(HttpStatusCode.BadRequest, problem.Status);
        Assert.Equal([ErrorCodes.Invalid], problem.Errors["status"]);
    }

    [Fact]
    public async Task The_patients_list_flags_patients_with_an_order_not_paid_in_full()
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);
        var token = $"Unpaidflag{Guid.NewGuid():N}";
        var none = await CreatePatientAsync(admin, fullName: token + " none");
        var settled = await CreatePatientAsync(admin, fullName: token + " settled");
        var owing = await CreatePatientAsync(admin, fullName: token + " owing");
        var test = await CreateTestAsync(admin, labCost: 0);
        await CreateOrderAsync(admin, ForPatient(settled.Id, test.Id) with { FirstPayment = new() { Amount = 10000, Method = PaymentMethods.Cash } });
        var open = await CreateOrderAsync(admin, ForPatient(owing.Id, test.Id) with { FirstPayment = new() { Amount = 100, Method = PaymentMethods.Cash } });

        async Task<Dictionary<Guid, bool>> FlagsAsync() =>
            (await admin.GetJsonAsync<PagedResult<PatientDto>>($"api/patients?includeUnpaid=true&search={token}")).Items.ToDictionary(p => p.Id, p => p.IsUnpaid);

        var flags = await FlagsAsync();
        Assert.Equal((false, false, true), (flags[none.Id], flags[settled.Id], flags[owing.Id]));

        await PayAsync(admin, open.Id, new() { Amount = 9900, Method = PaymentMethods.Cash });
        Assert.False((await FlagsAsync())[owing.Id]);
        var plain = (await admin.GetJsonAsync<PagedResult<PatientDto>>($"api/patients?search={token}")).Items;
        Assert.All(plain, p => Assert.Null(p.HasUnpaidOrders)); // the flag is only worked out when asked for
    }

    [Fact]
    public async Task The_dashboard_of_one_day_counts_its_orders_per_hour_by_payment_state_and_its_top_tests()
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);
        var today = DateOnly.FromDateTime(DateTime.Now);
        var url = $"{Url}/dashboard?from={today:yyyy-MM-dd}&to={today:yyyy-MM-dd}";
        var before = await admin.GetJsonAsync<OrderDashboardDto>(url);
        var patient = await CreatePatientAsync(admin);
        var popular = await CreateTestAsync(admin);
        var rare = await CreateTestAsync(admin);
        for (var i = 0; i < 3; i++)
        {
            await CreateOrderAsync(admin, ForPatient(patient.Id, popular.Id));
        }

        await CreateOrderAsync(admin, ForPatient(patient.Id, rare.Id));

        var after = await admin.GetJsonAsync<OrderDashboardDto>(url);

        Assert.Equal((today, today, DashboardBuckets.Hour), (after.Range.From, after.Range.To, after.Range.Bucket));
        Assert.Equal(today, after.Range.Today);
        Assert.False(string.IsNullOrWhiteSpace(after.Currency));
        Assert.Equal(Enumerable.Range(0, 24).Select(h => today.ToDateTime(TimeOnly.MinValue).AddHours(h)), after.Orders.Select(p => p.Start));
        Assert.Equal(after.Orders.Select(p => p.Start), after.RevenuePoints.Select(p => p.Start));
        Assert.Equal(4, after.Orders.Sum(p => p.Count) - before.Orders.Sum(p => p.Count));
        Assert.Equal(4, after.Stats.Unpaid - before.Stats.Unpaid);

        // Other tests order many tests today too: the list is capped, most ordered first.
        Assert.InRange(after.TopTests.Count, 1, OrderDashboardRules.TopTests);
        Assert.Equal(after.TopTests.OrderByDescending(t => t.Count).Select(t => t.Count), after.TopTests.Select(t => t.Count));
        var popularRow = after.TopTests.SingleOrDefault(t => t.LabTestId == popular.Id);
        if (popularRow is not null)
        {
            Assert.Equal((3, popular.Code, popular.Name), (popularRow.Count, popularRow.Code, popularRow.Name));
        }
        else
        {
            Assert.Equal(OrderDashboardRules.TopTests, after.TopTests.Count);
            Assert.All(after.TopTests, t => Assert.True(t.Count >= 3));
        }

        if (after.TopTests.Count < OrderDashboardRules.TopTests)
        {
            Assert.Equal(1, Assert.Single(after.TopTests, t => t.LabTestId == rare.Id).Count);
        }
    }

    [Fact]
    public async Task The_dashboard_of_today_adds_revenue_and_outstanding_from_a_partial_payment()
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);
        var today = DateOnly.FromDateTime(DateTime.Now);
        var url = $"{Url}/dashboard?from={today:yyyy-MM-dd}&to={today:yyyy-MM-dd}";
        var before = await admin.GetJsonAsync<OrderDashboardDto>(url);
        var patient = await CreatePatientAsync(admin);
        var test = await CreateTestAsync(admin, labCost: 500);

        await CreateOrderAsync(admin, ForPatient(patient.Id, test.Id) with
        {
            Addon = 5000,
            FirstPayment = new() { Amount = 2000, Method = PaymentMethods.Cash },
        });

        var after = await admin.GetJsonAsync<OrderDashboardDto>(url);

        Assert.False(string.IsNullOrWhiteSpace(after.Currency));
        Assert.Equal(before.Revenue + 2000, after.Revenue);
        Assert.Equal(before.Outstanding + 3500, after.Outstanding);
        Assert.Equal(after.Revenue, after.RevenuePoints.Sum(p => p.Amount));
        Assert.Equal(1, after.Stats.PartiallyPaid - before.Stats.PartiallyPaid);
    }

    [Fact]
    public async Task The_dashboard_period_stays_between_the_first_order_and_today_and_rejects_from_after_to()
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);
        var patient = await CreatePatientAsync(admin);
        var test = await CreateTestAsync(admin, labCost: 0);
        await CreateOrderAsync(admin, ForPatient(patient.Id, test.Id));

        var wide = await admin.GetJsonAsync<OrderDashboardDto>($"{Url}/dashboard?from=2000-01-01&to=2999-12-31");
        Assert.Equal((wide.Range.FirstDate, wide.Range.Today), (wide.Range.From, wide.Range.To));
        Assert.True(wide.Range.FirstDate <= wide.Range.Today);
        Assert.Equal(wide.Range.Today, DateOnly.FromDateTime(DateTime.Now));

        var standard = await admin.GetJsonAsync<OrderDashboardDto>($"{Url}/dashboard");
        Assert.Equal(standard.Range.Today, standard.Range.To);
        Assert.True(standard.Range.From >= standard.Range.FirstDate);
        Assert.True(standard.Range.To.DayNumber - standard.Range.From.DayNumber < DashboardRangeRules.DefaultDays);

        var problem = await ProblemResponse.ReadAsync(await admin.GetAsync($"{Url}/dashboard?from=2026-02-02&to=2026-02-01", Ct));
        Assert.Equal(HttpStatusCode.BadRequest, problem.Status);
        Assert.Equal([ErrorCodes.Invalid], problem.Errors["From"]);
    }

    [Fact]
    public async Task The_list_can_be_limited_to_one_patients_orders()
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);
        var first = await CreatePatientAsync(admin);
        var second = await CreatePatientAsync(admin);
        var test = await CreateTestAsync(admin, labCost: 0);
        var a1 = await CreateOrderAsync(admin, ForPatient(first.Id, test.Id));
        var a2 = await CreateOrderAsync(admin, ForPatient(first.Id, test.Id));
        var b1 = await CreateOrderAsync(admin, ForPatient(second.Id, test.Id));

        var firstOrders = await admin.GetJsonAsync<PagedResult<OrderListItemDto>>($"{Url}?patientId={first.Id}");
        var secondOrders = await admin.GetJsonAsync<PagedResult<OrderListItemDto>>($"{Url}?patientId={second.Id}");

        Assert.Equal([a2.Number, a1.Number], firstOrders.Items.Select(o => o.Number));
        Assert.Equal([b1.Number], secondOrders.Items.Select(o => o.Number));
        Assert.Empty((await admin.GetJsonAsync<PagedResult<OrderListItemDto>>($"{Url}?patientId={Guid.NewGuid()}")).Items);
    }

    [Fact]
    public async Task An_added_payment_updates_the_paid_amount_status_and_payments()
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);
        var patient = await CreatePatientAsync(admin);
        var test = await CreateTestAsync(admin, labCost: 0);
        var order = await CreateOrderAsync(admin, ForPatient(patient.Id, test.Id) with
        {
            FirstPayment = new() { Amount = 2500, Method = PaymentMethods.Cash },
        });

        var partly = await PayAsync(admin, order.Id, new() { Amount = 3000, Method = PaymentMethods.Card, Notes = " Visa " });
        Assert.Equal((OrderStatuses.PartiallyPaid, 5500L, 4500L), (partly.Status, partly.Paid, partly.Balance));
        Assert.Equal(
            [(PaymentTypes.Payment, PaymentMethods.Cash, 2500L, (string?)null), (PaymentTypes.Payment, PaymentMethods.Card, 3000L, "Visa")],
            partly.Payments.Select(p => (p.Type, p.Method, p.Amount, p.Notes)).ToList());

        var settled = await PayAsync(admin, order.Id, new() { Amount = 4500, Method = PaymentMethods.Transfer });
        Assert.Equal((OrderStatuses.Paid, 10000L, 0L), (settled.Status, settled.Paid, settled.Balance));

        var listed = (await admin.GetJsonAsync<PagedResult<OrderListItemDto>>($"{Url}?search={order.Number}")).Items.Single();
        Assert.Equal((10000L, OrderStatuses.Paid), (listed.Paid, listed.Status));
    }

    [Fact]
    public async Task A_payment_over_what_is_still_due_returns_400_and_saves_nothing()
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);
        var patient = await CreatePatientAsync(admin);
        var test = await CreateTestAsync(admin, labCost: 0);
        var order = await CreateOrderAsync(admin, ForPatient(patient.Id, test.Id) with
        {
            FirstPayment = new() { Amount = 4000, Method = PaymentMethods.Cash },
        });

        var problem = await ProblemResponse.ReadAsync(
            await admin.PostAsJsonAsync(
                $"{Url}/{order.Id}/payments",
                new AddPaymentRequest { Amount = 6001, Method = PaymentMethods.Cash, Version = order.Version },
                Ct));

        Assert.Equal(HttpStatusCode.BadRequest, problem.Status);
        Assert.Equal([ErrorCodes.ExceedsBalance], problem.Errors["Amount"]);
        Assert.Equal(4000L, (await admin.GetJsonAsync<OrderDetailsDto>($"{Url}/{order.Id}")).Paid);

        var settled = await PayAsync(admin, order.Id, new() { Amount = 6000, Method = PaymentMethods.Cash });
        var again = await ProblemResponse.ReadAsync(
            await admin.PostAsJsonAsync(
                $"{Url}/{order.Id}/payments",
                new AddPaymentRequest { Amount = 1, Method = PaymentMethods.Cash, Version = settled.Version },
                Ct));
        Assert.Equal(OrderStatuses.Paid, settled.Status);
        Assert.Equal([ErrorCodes.ExceedsBalance], again.Errors["Amount"]);
    }

    [Fact]
    public async Task An_added_payment_is_validated_and_needs_an_existing_order_and_the_admin_role()
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);

        var invalid = await ProblemResponse.ReadAsync(
            await admin.PostAsJsonAsync($"{Url}/{Guid.NewGuid()}/payments", new AddPaymentRequest { Amount = 0, Method = "Gold", Version = 0 }, Ct));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.Status);

        var omittedVersion = await ProblemResponse.ReadAsync(
            await admin.PostAsJsonAsync($"{Url}/{Guid.NewGuid()}/payments", new AddPaymentRequest { Amount = 100, Method = PaymentMethods.Cash }, Ct));
        Assert.Equal(HttpStatusCode.BadRequest, omittedVersion.Status);
        Assert.Equal([ErrorCodes.Required], omittedVersion.Errors["Version"]);

        var missing = await ProblemResponse.ReadAsync(
            await admin.PostAsJsonAsync(
                $"{Url}/{Guid.NewGuid()}/payments",
                new AddPaymentRequest { Amount = 100, Method = PaymentMethods.Cash, Version = 0 },
                Ct));
        Assert.Equal((HttpStatusCode.NotFound, ErrorCodes.NotFound), (missing.Status, missing.Code));

        var super = await factory.CreateClientAsAsync(TestUsers.Super);
        var forbidden = await super.PostAsJsonAsync(
            $"{Url}/{Guid.NewGuid()}/payments",
            new AddPaymentRequest { Amount = 100, Method = PaymentMethods.Cash, Version = 0 },
            Ct);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }

    [Fact]
    public async Task Creating_an_order_reads_the_patient_and_the_tests_once()
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);
        var patient = await CreatePatientAsync(admin);
        var first = await CreateTestAsync(admin);
        var second = await CreateTestAsync(admin);

        factory.Sql.Clear();
        await CreateOrderAsync(admin, new CreateOrderRequest
        {
            PatientId = patient.Id,
            Items = [new() { LabTestId = first.Id }, new() { LabTestId = second.Id }],
        });

        // Read inside the serializable transaction only (no separate pre-read plus last-moment re-check).
        var reads = factory.Sql.Queries.Where(q => !q.Contains("INSERT", StringComparison.Ordinal)).ToList();
        Assert.Single(reads, q => q.Contains("FROM patients", StringComparison.Ordinal));
        Assert.Single(reads, q => q.Contains("FROM lab_tests", StringComparison.Ordinal));
    }

    private static async Task<OrderDetailsDto> PayAsync(HttpClient admin, Guid orderId, AddPaymentRequest request)
    {
        var current = await admin.GetJsonAsync<OrderDetailsDto>($"{Url}/{orderId}");
        var response = await admin.PostAsJsonAsync($"{Url}/{orderId}/payments", request with { Version = current.Version }, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<OrderDetailsDto>(Ct))!;
    }

    [Fact]
    public async Task Updating_a_payment_recalculates_paid_status_and_balance()
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);
        var patient = await CreatePatientAsync(admin);
        var test = await CreateTestAsync(admin, labCost: 0);
        var order = await CreateOrderAsync(admin, ForPatient(patient.Id, test.Id) with
        {
            FirstPayment = new() { Amount = 4000, Method = PaymentMethods.Cash, Notes = "first" },
        });
        var paymentId = order.Payments.Single().Id;

        var response = await admin.PutAsJsonAsync(
            $"{Url}/{order.Id}/payments/{paymentId}",
            new UpdatePaymentRequest { Amount = 10000, Method = PaymentMethods.Card, Notes = " settled ", Version = order.Version },
            Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var updated = (await response.Content.ReadFromJsonAsync<OrderDetailsDto>(Ct))!;

        Assert.Equal((OrderStatuses.Paid, 10000L, 0L), (updated.Status, updated.Paid, updated.Balance));
        Assert.Equal(
            (paymentId, PaymentMethods.Card, 10000L, "settled"),
            (updated.Payments.Single().Id, updated.Payments.Single().Method, updated.Payments.Single().Amount, updated.Payments.Single().Notes));

        var over = await ProblemResponse.ReadAsync(await admin.PutAsJsonAsync(
            $"{Url}/{order.Id}/payments/{paymentId}",
            new UpdatePaymentRequest { Amount = 10001, Method = PaymentMethods.Cash, Version = updated.Version },
            Ct));
        Assert.Equal(HttpStatusCode.BadRequest, over.Status);
        Assert.Equal([ErrorCodes.ExceedsBalance], over.Errors["Amount"]);
    }

    [Fact]
    public async Task Deleting_a_payment_recalculates_paid_status_and_balance()
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);
        var patient = await CreatePatientAsync(admin);
        var test = await CreateTestAsync(admin, labCost: 0);
        var order = await CreateOrderAsync(admin, ForPatient(patient.Id, test.Id) with
        {
            FirstPayment = new() { Amount = 2500, Method = PaymentMethods.Cash },
        });
        var second = await PayAsync(admin, order.Id, new() { Amount = 3000, Method = PaymentMethods.Card });
        var firstId = second.Payments[0].Id;
        var secondId = second.Payments[1].Id;

        var afterDelete = await admin.DeleteAsync($"{Url}/{order.Id}/payments/{firstId}?version={second.Version}", Ct);
        Assert.Equal(HttpStatusCode.OK, afterDelete.StatusCode);
        var remaining = (await afterDelete.Content.ReadFromJsonAsync<OrderDetailsDto>(Ct))!;

        Assert.Equal((OrderStatuses.PartiallyPaid, 3000L, 7000L), (remaining.Status, remaining.Paid, remaining.Balance));
        Assert.Equal([secondId], remaining.Payments.Select(p => p.Id).ToList());

        var cleared = await admin.DeleteAsync($"{Url}/{order.Id}/payments/{secondId}?version={remaining.Version}", Ct);
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
        var unpaid = (await cleared.Content.ReadFromJsonAsync<OrderDetailsDto>(Ct))!;
        Assert.Equal((OrderStatuses.Pending, 0L, 10000L), (unpaid.Status, unpaid.Paid, unpaid.Balance));
        Assert.Empty(unpaid.Payments);

        var listed = (await admin.GetJsonAsync<PagedResult<OrderListItemDto>>($"{Url}?search={order.Number}")).Items.Single();
        Assert.Equal((0L, OrderStatuses.Pending), (listed.Paid, listed.Status));
    }

    [Fact]
    public async Task A_stale_order_version_on_payment_returns_409_concurrency_conflict()
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);
        var patient = await CreatePatientAsync(admin);
        var test = await CreateTestAsync(admin, labCost: 0);
        var order = await CreateOrderAsync(admin, ForPatient(patient.Id, test.Id) with
        {
            FirstPayment = new() { Amount = 1000, Method = PaymentMethods.Cash },
        });
        var paymentId = order.Payments.Single().Id;
        var stale = order.Version;

        await PayAsync(admin, order.Id, new() { Amount = 500, Method = PaymentMethods.Cash });

        var add = await ProblemResponse.ReadAsync(await admin.PostAsJsonAsync(
            $"{Url}/{order.Id}/payments",
            new AddPaymentRequest { Amount = 100, Method = PaymentMethods.Cash, Version = stale },
            Ct));
        Assert.Equal((HttpStatusCode.Conflict, ErrorCodes.ConcurrencyConflict), (add.Status, add.Code));

        var update = await ProblemResponse.ReadAsync(await admin.PutAsJsonAsync(
            $"{Url}/{order.Id}/payments/{paymentId}",
            new UpdatePaymentRequest { Amount = 200, Method = PaymentMethods.Cash, Version = stale },
            Ct));
        Assert.Equal((HttpStatusCode.Conflict, ErrorCodes.ConcurrencyConflict), (update.Status, update.Code));

        var delete = await ProblemResponse.ReadAsync(await admin.DeleteAsync(
            $"{Url}/{order.Id}/payments/{paymentId}?version={stale}", Ct));
        Assert.Equal((HttpStatusCode.Conflict, ErrorCodes.ConcurrencyConflict), (delete.Status, delete.Code));

        var omitted = await ProblemResponse.ReadAsync(await admin.DeleteAsync(
            $"{Url}/{order.Id}/payments/{paymentId}", Ct));
        Assert.Equal(HttpStatusCode.BadRequest, omitted.Status);
        Assert.Equal([ErrorCodes.Required], omitted.Errors["Version"]);
    }

    [Fact]
    public async Task Updating_or_deleting_a_payment_needs_an_existing_order_payment_and_the_admin_role()
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);
        var patient = await CreatePatientAsync(admin);
        var test = await CreateTestAsync(admin, labCost: 0);
        var order = await CreateOrderAsync(admin, ForPatient(patient.Id, test.Id) with
        {
            FirstPayment = new() { Amount = 1000, Method = PaymentMethods.Cash },
        });
        var paymentId = order.Payments.Single().Id;

        var missingPayment = await ProblemResponse.ReadAsync(await admin.PutAsJsonAsync(
            $"{Url}/{order.Id}/payments/{Guid.NewGuid()}",
            new UpdatePaymentRequest { Amount = 500, Method = PaymentMethods.Cash, Version = order.Version },
            Ct));
        Assert.Equal((HttpStatusCode.NotFound, ErrorCodes.NotFound), (missingPayment.Status, missingPayment.Code));

        var missingOrder = await ProblemResponse.ReadAsync(await admin.DeleteAsync(
            $"{Url}/{Guid.NewGuid()}/payments/{paymentId}?version=0", Ct));
        Assert.Equal((HttpStatusCode.NotFound, ErrorCodes.NotFound), (missingOrder.Status, missingOrder.Code));

        var super = await factory.CreateClientAsAsync(TestUsers.Super);
        Assert.Equal(HttpStatusCode.Forbidden, (await super.PutAsJsonAsync(
            $"{Url}/{order.Id}/payments/{paymentId}",
            new UpdatePaymentRequest { Amount = 500, Method = PaymentMethods.Cash, Version = order.Version },
            Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await super.DeleteAsync(
            $"{Url}/{order.Id}/payments/{paymentId}?version={order.Version}", Ct)).StatusCode);
    }

    [Fact]
    public async Task Unknown_order_returns_404()
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);

        var problem = await ProblemResponse.ReadAsync(await admin.GetAsync($"{Url}/{Guid.NewGuid()}", Ct));

        Assert.Equal((HttpStatusCode.NotFound, ErrorCodes.NotFound), (problem.Status, problem.Code));
    }

    [Fact]
    public async Task The_list_is_newest_first_and_pages()
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);
        var patient = await CreatePatientAsync(admin);
        var test = await CreateTestAsync(admin, labCost: 0);
        var older = await CreateOrderAsync(admin, ForPatient(patient.Id, test.Id));
        var newer = await CreateOrderAsync(admin, ForPatient(patient.Id, test.Id));

        var firstPage = await admin.GetJsonAsync<PagedResult<OrderListItemDto>>($"{Url}?page=1&pageSize=1&search={Uri.EscapeDataString(patient.FullName)}");
        var secondPage = await admin.GetJsonAsync<PagedResult<OrderListItemDto>>($"{Url}?page=2&pageSize=1&search={Uri.EscapeDataString(patient.FullName)}");

        Assert.Equal(2, firstPage.TotalCount);
        Assert.Equal(newer.Id, firstPage.Items.Single().Id);
        Assert.Equal(older.Id, secondPage.Items.Single().Id);
    }

    [Theory]
    [InlineData("ab")]
    [InlineData("a b")]
    [InlineData("ـمـ")]
    public async Task Search_with_fewer_than_3_letters_or_digits_returns_400_min_length(string search)
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);

        var response = await admin.GetAsync($"{Url}?search={Uri.EscapeDataString(search)}", Ct);

        var problem = await ProblemResponse.ReadAsync(response);
        Assert.Equal(HttpStatusCode.BadRequest, problem.Status);
        Assert.Equal(["min_length|3"], problem.Errors["Search"]);
    }

    [Theory]
    [InlineData("فاطمة")]
    [InlineData("فاطِمه")]
    public async Task Search_finds_the_patient_name_however_it_was_typed(string term)
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);
        var patient = await CreatePatientAsync(admin, $"فاطمة {Guid.NewGuid():N}");
        var order = await CreateOrderAsync(admin, ForPatient(patient.Id, (await CreateTestAsync(admin)).Id));

        var page = await admin.GetJsonAsync<PagedResult<OrderListItemDto>>($"{Url}?search={Uri.EscapeDataString(term)}&pageSize=100");

        Assert.Contains(page.Items, o => o.Id == order.Id);
    }

    [Fact]
    public async Task Search_matches_the_phone_in_any_digits_and_the_number()
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);
        var digits = Random.Shared.NextInt64(100_000_000, 999_999_999).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var patient = await CreatePatientAsync(admin, phone: "01" + digits);
        var order = await CreateOrderAsync(admin, ForPatient(patient.Id, (await CreateTestAsync(admin)).Id));
        var arabicDigits = string.Concat(digits.Select(d => (char)('\u0660' + (d - '0'))));

        var byPhone = await admin.GetJsonAsync<PagedResult<OrderListItemDto>>($"{Url}?search={Uri.EscapeDataString(arabicDigits)}");
        var byNumber = await admin.GetJsonAsync<PagedResult<OrderListItemDto>>($"{Url}?search={order.Number.ToLowerInvariant()}");

        Assert.Equal(order.Id, byPhone.Items.Single().Id);
        Assert.Equal(order.Id, byNumber.Items.Single().Id);

        await using var scope = factory.Services.CreateAsyncScope();
        var searchText = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Orders
            .Where(o => o.Id == order.Id).Select(o => o.SearchText).SingleAsync(Ct);
        Assert.Contains(SearchText.Normalize(patient.Phone), searchText);
        Assert.Contains(SearchText.Normalize(order.Number), searchText);
    }

    private static CreatePatientRequest NewPatient() => new()
    {
        FullName = $"Patient {Guid.NewGuid():N}", Phone = "01000000000", Gender = Genders.Male,
    };

    [Fact]
    public async Task Deleting_a_patient_is_refused_while_they_have_orders()
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);
        var patient = await CreatePatientAsync(admin);
        var test = await CreateTestAsync(admin, labCost: 0);
        await CreateOrderAsync(admin, ForPatient(patient.Id, test.Id));

        var problem = await ProblemResponse.ReadAsync(await admin.DeleteAsync($"api/patients/{patient.Id}", Ct));

        Assert.Equal((HttpStatusCode.Conflict, ErrorCodes.PatientHasOrders), (problem.Status, problem.Code));
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync($"api/patients/{patient.Id}", Ct)).StatusCode);

        var super = await factory.CreateClientAsAsync(TestUsers.Super);
        var log = await super.GetJsonAsync<CursorPage<ActivityLogListItemDto>>("api/activity-logs?search=patients.&pageSize=100");
        Assert.Contains(log.Items, i => i.Action == "patients.delete_refused");
    }

    [Fact]
    public async Task Deleting_an_order_removes_its_tests_and_payments_and_lets_the_patient_be_deleted()
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);
        var patient = await CreatePatientAsync(admin);
        var first = await CreateTestAsync(admin, labCost: 0);
        var second = await CreateTestAsync(admin, labCost: 0);
        var order = await CreateOrderAsync(admin, new CreateOrderRequest
        {
            PatientId = patient.Id,
            Items = [new() { LabTestId = first.Id }, new() { LabTestId = second.Id }],
            Addon = 10000,
            FirstPayment = new() { Amount = 2000, Method = PaymentMethods.Cash },
        });
        var paid = await PayAsync(admin, order.Id, new() { Amount = 3000, Method = PaymentMethods.Card });

        var response = await admin.DeleteAsync($"{Url}/{order.Id}?version={paid.Version}", Ct);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"{Url}/{order.Id}", Ct)).StatusCode);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Equal(0, await db.OrderItems.CountAsync(i => i.OrderId == order.Id, Ct));
            Assert.Equal(0, await db.Set<Payment>().CountAsync(p => p.OrderId == order.Id, Ct));
            Assert.Equal(2, await db.LabTests.CountAsync(t => t.Id == first.Id || t.Id == second.Id, Ct)); // the catalog stays
        }

        Assert.Empty((await admin.GetJsonAsync<PagedResult<OrderListItemDto>>($"{Url}?patientId={patient.Id}")).Items);
        Assert.Empty((await admin.GetJsonAsync<PatientDetailsDto>($"api/patients/{patient.Id}/details")).Orders);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"api/patients/{patient.Id}", Ct)).StatusCode);

        var super = await factory.CreateClientAsAsync(TestUsers.Super);
        var log = await super.GetJsonAsync<CursorPage<ActivityLogListItemDto>>("api/activity-logs?search=orders.deleted&pageSize=100");
        Assert.Contains(log.Items, i => i.Action == "orders.deleted");
    }

    [Fact]
    public async Task Deleting_an_order_needs_its_current_version_an_existing_order_and_the_admin_role()
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);
        var patient = await CreatePatientAsync(admin);
        var test = await CreateTestAsync(admin, labCost: 0);
        var order = await CreateOrderAsync(admin, ForPatient(patient.Id, test.Id));
        var stale = order.Version;
        var paid = await PayAsync(admin, order.Id, new() { Amount = 1000, Method = PaymentMethods.Cash });

        var conflict = await ProblemResponse.ReadAsync(await admin.DeleteAsync($"{Url}/{order.Id}?version={stale}", Ct));
        Assert.Equal((HttpStatusCode.Conflict, ErrorCodes.ConcurrencyConflict), (conflict.Status, conflict.Code));

        var omitted = await ProblemResponse.ReadAsync(await admin.DeleteAsync($"{Url}/{order.Id}", Ct));
        Assert.Equal(HttpStatusCode.BadRequest, omitted.Status);
        Assert.Equal([ErrorCodes.Required], omitted.Errors["Version"]);

        var missing = await ProblemResponse.ReadAsync(await admin.DeleteAsync($"{Url}/{Guid.NewGuid()}?version=0", Ct));
        Assert.Equal((HttpStatusCode.NotFound, ErrorCodes.NotFound), (missing.Status, missing.Code));

        var super = await factory.CreateClientAsAsync(TestUsers.Super);
        Assert.Equal(HttpStatusCode.Forbidden, (await super.DeleteAsync($"{Url}/{order.Id}?version={paid.Version}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.CreateClient().DeleteAsync($"{Url}/{order.Id}?version={paid.Version}", Ct)).StatusCode);

        // Nothing above removed it.
        var kept = await admin.GetJsonAsync<OrderDetailsDto>($"{Url}/{order.Id}");
        Assert.Equal((1, 1000L), (kept.Items.Count, kept.Paid));
    }

    private static CreateOrderRequest ForPatient(Guid patientId, Guid testId) =>
        new() { PatientId = patientId, Items = [new() { LabTestId = testId }], Addon = 10000 };

    private static async Task<OrderDetailsDto> CreateOrderAsync(HttpClient admin, CreateOrderRequest request)
    {
        var response = await admin.PostAsJsonAsync(Url, request, Ct);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<OrderDetailsDto>(Ct))!;
    }

    private static async Task<PatientDto> CreatePatientAsync(HttpClient admin, string? fullName = null, string phone = "01000000000")
    {
        var response = await admin.PostAsJsonAsync("api/patients", NewPatient() with { FullName = fullName ?? $"Patient {Guid.NewGuid():N}", Phone = phone }, Ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<PatientDto>(Ct))!;
    }

    private static async Task<LabTestDto> CreateTestAsync(HttpClient admin, long labCost = 500, bool isActive = true)
    {
        var code = $"T{Guid.NewGuid():N}"[..12].ToUpperInvariant();
        var response = await admin.PostAsJsonAsync(
            "api/lab-tests", new CreateLabTestRequest { Code = code, Name = $"Test {code}", LabCost = labCost }, Ct);
        response.EnsureSuccessStatusCode();
        var test = (await response.Content.ReadFromJsonAsync<LabTestDto>(Ct))!;
        if (isActive)
        {
            return test;
        }

        var update = await admin.PutAsJsonAsync($"api/lab-tests/{test.Id}", new UpdateLabTestRequest
        {
            Code = test.Code, Name = test.Name, LabCost = test.LabCost, IsActive = false, Version = test.Version,
        }, Ct);
        update.EnsureSuccessStatusCode();
        return (await update.Content.ReadFromJsonAsync<LabTestDto>(Ct))!;
    }

    [Fact]
    public async Task Concurrent_payments_with_the_same_version_accept_one_and_conflict_the_other()
    {
        var a = await factory.CreateClientAsAsync(TestUsers.Admin);
        var b = await factory.CreateClientAsAsync(TestUsers.Admin);
        var patient = await CreatePatientAsync(a);
        var test = await CreateTestAsync(a, labCost: 0);
        var order = await CreateOrderAsync(a, ForPatient(patient.Id, test.Id) with { Addon = 10_000 });
        var version = order.Version;
        var body = new AddPaymentRequest { Amount = 6_000, Method = PaymentMethods.Cash, Version = version };

        var responses = await Task.WhenAll(
            a.PostAsJsonAsync($"{Url}/{order.Id}/payments", body, Ct),
            b.PostAsJsonAsync($"{Url}/{order.Id}/payments", body, Ct));

        Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.Conflict));

        var details = await a.GetJsonAsync<OrderDetailsDto>($"{Url}/{order.Id}");
        Assert.Equal((6_000L, 4_000L, 1), (details.Paid, details.Balance, details.Payments.Count));
    }

    [Fact]
    public async Task Changing_the_clinic_currency_does_not_rewrite_an_existing_order_currency()
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);
        var patient = await CreatePatientAsync(admin);
        var test = await CreateTestAsync(admin, labCost: 1000);
        var before = (await admin.GetJsonAsync<ClinicSettingsDto>("api/clinic-settings")).CurrencyCode;
        var order = await CreateOrderAsync(admin, ForPatient(patient.Id, test.Id));
        Assert.Equal(before, order.Currency);

        var other = Currencies.All.First(c => c != before);
        var settings = await admin.GetJsonAsync<ClinicSettingsDto>("api/clinic-settings");
        (await admin.PutAsJsonAsync(
            "api/clinic-settings",
            new UpdateClinicSettingsRequest
            {
                Name = settings.Name,
                Address = settings.Address,
                Phone = settings.Phone,
                CurrencyCode = other,
                Version = settings.Version,
            },
            Ct)).EnsureSuccessStatusCode();

        try
        {
            var details = await admin.GetJsonAsync<OrderDetailsDto>($"{Url}/{order.Id}");
            var listed = (await admin.GetJsonAsync<PagedResult<OrderListItemDto>>($"{Url}?search={order.Number}")).Items.Single();
            Assert.Equal(before, details.Currency);
            Assert.Equal(before, listed.Currency);
            Assert.Equal(other, (await admin.GetJsonAsync<ClinicSettingsDto>("api/clinic-settings")).CurrencyCode);
        }
        finally
        {
            var current = await admin.GetJsonAsync<ClinicSettingsDto>("api/clinic-settings");
            await admin.PutAsJsonAsync(
                "api/clinic-settings",
                new UpdateClinicSettingsRequest
                {
                    Name = current.Name,
                    Address = current.Address,
                    Phone = current.Phone,
                    CurrencyCode = before,
                    Version = current.Version,
                },
                Ct);
        }
    }

    [Fact]
    public async Task Repeating_create_with_the_same_client_request_id_returns_the_same_order()
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);
        var patient = await CreatePatientAsync(admin);
        var test = await CreateTestAsync(admin, labCost: 1000);
        var key = Guid.NewGuid();
        var request = ForPatient(patient.Id, test.Id) with { ClientRequestId = key };

        var first = await CreateOrderAsync(admin, request);
        var second = await CreateOrderAsync(admin, request);

        Assert.Equal(first.Id, second.Id);
        Assert.Equal(first.Number, second.Number);
        Assert.True(await CountOrdersWithClientRequestIdAsync(key) == 1);
    }

    [Fact]
    public async Task Repeating_add_payment_with_the_same_client_request_id_does_not_double_charge()
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);
        var patient = await CreatePatientAsync(admin);
        var test = await CreateTestAsync(admin, labCost: 0);
        var order = await CreateOrderAsync(admin, ForPatient(patient.Id, test.Id) with { Addon = 10_000 });
        var key = Guid.NewGuid();
        var body = new AddPaymentRequest
        {
            Amount = 4_000,
            Method = PaymentMethods.Cash,
            ClientRequestId = key,
        };

        var first = await PayAsync(admin, order.Id, body);
        var second = await PayAsync(admin, order.Id, body);

        Assert.Equal(first.Paid, second.Paid);
        Assert.Single(second.Payments);
        Assert.True(await CountPaymentsWithClientRequestIdAsync(key) == 1);
    }

    [Fact]
    public async Task Parallel_creates_all_succeed_with_their_own_numbers()
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);
        var patient = await CreatePatientAsync(admin);
        var test = await CreateTestAsync(admin, labCost: 1000);

        // Serializable transactions that all take from the same number row: losers are rolled back by PostgreSQL
        // (40001) and must be run again, not answered with 500.
        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => admin.PostAsJsonAsync(
            Url,
            i % 2 == 0
                ? ForPatient(patient.Id, test.Id)
                : new CreateOrderRequest { NewPatient = NewPatient(), Items = [new() { LabTestId = test.Id }] },
            Ct)));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.Created, r.StatusCode));
        var numbers = await Task.WhenAll(responses.Select(async r => (await r.Content.ReadFromJsonAsync<OrderDetailsDto>(Ct))!.Number));
        Assert.Equal(numbers.Length, numbers.Distinct().Count());
    }

    [Fact]
    public async Task Parallel_creates_with_the_same_client_request_id_save_one_order()
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);
        var patient = await CreatePatientAsync(admin);
        var test = await CreateTestAsync(admin, labCost: 1000);
        var key = Guid.NewGuid();
        var request = ForPatient(patient.Id, test.Id) with { ClientRequestId = key };

        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => admin.PostAsJsonAsync(Url, request, Ct)));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.Created, r.StatusCode));
        var ids = await Task.WhenAll(responses.Select(async r => (await r.Content.ReadFromJsonAsync<OrderDetailsDto>(Ct))!.Id));
        Assert.Single(ids.Distinct());
        Assert.Equal(1, await CountOrdersWithClientRequestIdAsync(key));
    }

    [Fact]
    public async Task Creating_an_order_for_a_soft_deleted_patient_is_refused()
    {
        var admin = await factory.CreateClientAsAsync(TestUsers.Admin);
        var patient = await CreatePatientAsync(admin);
        var test = await CreateTestAsync(admin);
        (await admin.DeleteAsync($"api/patients/{patient.Id}", Ct)).EnsureSuccessStatusCode();

        var problem = await ProblemResponse.ReadAsync(await admin.PostAsJsonAsync(Url, ForPatient(patient.Id, test.Id), Ct));

        Assert.Equal(HttpStatusCode.BadRequest, problem.Status);
        Assert.Equal([ErrorCodes.NotFound], problem.Errors[nameof(CreateOrderRequest.PatientId)]);
    }

    private async Task<int> CountOrdersWithClientRequestIdAsync(Guid key)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Orders
            .CountAsync(o => o.ClientRequestId == key, Ct);
    }

    private async Task<int> CountPaymentsWithClientRequestIdAsync(Guid key)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Set<Payment>()
            .CountAsync(p => p.ClientRequestId == key, Ct);
    }

    private async Task<int> CountPatientsNamedAsync(string fullName)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Patients
            .IgnoreQueryFilters().CountAsync(p => p.FullName == fullName, Ct);
    }

    private async Task<int> CountOrdersAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Orders.CountAsync(Ct);
    }

    private sealed class FixedNumber(long value) : INumberSequence
    {
        public Task<long> NextAsync(string name, CancellationToken cancellationToken) => Task.FromResult(value);
    }
}
