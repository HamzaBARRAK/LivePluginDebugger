using System;
using System.Activities;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Workflow;

namespace LPD.DemoPlugins
{
    /// <summary>
    /// Custom workflow activity for the "Local execution" mode. Use it in a classic workflow on account:
    /// Revenue = the account's revenue, Employees = its number of employees, Account = the account itself.
    /// It reads the account's name, computes a discount rate and returns a summary; it makes no write unless
    /// "Create a task" is true (the write is then blocked and listed by Live Plugin Debugger).
    /// </summary>
    public sealed class AccountDiscountActivity : CodeActivity
    {
        [Input("Revenue")]
        public InArgument<Money> Revenue { get; set; }

        [Input("Employees")]
        public InArgument<int> Employees { get; set; }

        [Input("Account")]
        [ReferenceTarget("account")]
        public InArgument<EntityReference> Account { get; set; }

        [Input("Note")]
        [Default("none")]
        public InArgument<string> Note { get; set; }

        [Input("Create a task")]
        [Default("False")]
        public InArgument<bool> CreateTask { get; set; }

        [Output("Discount rate")]
        public OutArgument<decimal> DiscountRate { get; set; }

        [Output("Summary")]
        public OutArgument<string> Summary { get; set; }

        protected override void Execute(CodeActivityContext executionContext)
        {
            var context = executionContext.GetExtension<IWorkflowContext>();
            var tracing = executionContext.GetExtension<ITracingService>();
            var factory = executionContext.GetExtension<IOrganizationServiceFactory>();
            var service = factory.CreateOrganizationService(context.UserId);

            var revenue = Revenue.Get(executionContext)?.Value ?? 0m;
            var employees = Employees.Get(executionContext);
            var account = Account.Get(executionContext);
            tracing.Trace("AccountDiscountActivity: {0} {1}, stage {2}, mode {3}", context.MessageName, context.PrimaryEntityName, context.StageName, context.WorkflowMode);

            // Breakpoint here: business code of the activity.
            var rate = revenue > 1000000m ? 0.10m : employees > 50 ? 0.05m : 0.02m;
            var name = account == null ? "(no account)" : service.Retrieve(account.LogicalName, account.Id, new Microsoft.Xrm.Sdk.Query.ColumnSet("name")).GetAttributeValue<string>("name");

            if (CreateTask.Get(executionContext) && account != null)
            {
                service.Create(new Entity("task")
                {
                    ["subject"] = "Discount " + rate.ToString("P0") + " for " + name,
                    ["regardingobjectid"] = account
                });
            }

            DiscountRate.Set(executionContext, rate);
            Summary.Set(executionContext, name + ": " + rate.ToString("P0") + " (" + Note.Get(executionContext) + ")");
        }
    }
}
