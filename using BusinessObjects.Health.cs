using BusinessObjects.Health.Agreement;
using DevExpress.ExpressApp;
using DevExpress.ExpressApp.Actions;
using DevExpress.ExpressApp.DC;
using DevExpress.ExpressApp.Xpo;
using DevExpress.Persistent.Base;
using DevExpress.Persistent.Validation;
using DevExpress.Xpo;
using DevExpress.XtraEditors;
using DoSo.BaseModule.BaseMethods;
using DoSo.BaseModule.DoSoUnitOfWork;
using DoSo.Core.Insurance.Module.Controllers.Infrastructure;
using DoSo.Core_Insurance.DomainLogic.InvoiceGeneration;
using PotentialClients.Module.BusinessObjects.FinancialSection;
using PotentialClients.Module.BusinessObjects.Policy;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Forms;
using static DoSo.Core_Insurance.DomainLogic.InvoiceGeneration.InvoiceCore;

namespace DoSo.Core_Insurance.Module.Controllers.Controllers.Health
{
    /// <summary>
    /// Controller for managing health insurance invoice generation and updates within DevExpress XAF.
    /// </summary>
    public class HealthInvoiceBaseViewController : ObjectViewController<ObjectView, InvoiceBase>
    {
        PopupWindowShowActionWrapper generateInvoice = null;

        protected override void OnViewControlsCreated()
        {
            base.OnViewControlsCreated();
            generateInvoice.PopupWindowShowAction.Active["ShowInListView"] = View is DevExpress.ExpressApp.ListView;
        }

        public HealthInvoiceBaseViewController()
        {
            AddActions();
        }

        private void AddActions()
        {
            // Action to regenerate an existing invoice
            var reloadInvoiceAction = new SimpleAction(this, "ReGenerateInvoice", PredefinedCategory.View)
            {
                Caption = "Update Invoice",
                TargetViewType = ViewType.Any,
                TargetObjectType = typeof(InvoiceBase)
            };

            reloadInvoiceAction.Execute += (sender, e) =>
            {
                using (var uow = DoSoUnitOfWork.Create("InvoiceReload"))
                {
                    if (View.SelectedObjects.Count == 0) return;

                    var selectedInvoice = View.SelectedObjects[0] as InvoiceBase;

                    if (!selectedInvoice.IsHealth)
                    {
                        XtraMessageBox.Show("Please select a health insurance invoice.", "Invoice Update", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        return;
                    }

                    View.ObjectSpace.CommitChanges();

                    var invoice = uow.GetObjectByKey<InvoiceBase>(selectedInvoice.ID);

                    // Clear existing schedules and policies before regeneration
                    while (invoice.SchedulesCollection.Count > 0)
                    {
                        invoice.SchedulesCollection.Remove(invoice.SchedulesCollection[0]);
                    }

                    while (invoice.PoliciesCollection.Count > 0)
                    {
                        invoice.PoliciesCollection.Remove(invoice.PoliciesCollection[0]);
                    }

                    uow.CommitChanges();

                    var policies = GetPolicies(invoice.Agreement as Health_Agreement, invoice.FromDate, invoice.ToDate);

                    var invoices = InvoiceCreationLogic.CreateInvoices(policies, invoice.FromDate, invoice.ToDate, firstSchedule: false, 
                        invoice.IsAutomatic ? InvoiceGenerationTypeEnum.Automatic : InvoiceGenerationTypeEnum.Manual, isHealth: invoice.IsHealth)
                        .ToList();

                    if (invoices.Any())
                    {
                        invoice.LoadCore(invoices.First());
                        uow.CommitChanges();
                    }

                    View.ObjectSpace.Refresh();
                    XtraMessageBox.Show("Invoice update completed successfully.", "Invoice Update", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            };

            // Action to generate a new invoice for a specific agreement
            generateInvoice = PopupWindowShowActionWrapper.Create(this, PredefinedCategory.View, "Generate Agreement Invoice", "GenerateAgreementInvoice",
                e =>
                {
                    var os = ObjectSpace as XPObjectSpace ?? throw new InvalidOperationException();
                    var agreementId = ((View.ObjectSpace?.Owner as DetailView)?.CurrentObject as Health_Agreement)?.ID;

                    var invoiceHelper = new AgreementInvoiceGenerationHelper(os.Session)
                    {
                        Agreement = agreementId.HasValue ? os.GetObjectByKey<Health_Agreement>(agreementId) : null
                    };

                    var view = Application.CreateDetailView(os, invoiceHelper, false);
                    e.DialogController.SaveOnAccept = false;

                    e.DialogController.Accepting += (s, args) =>
                    {
                        var helper = view.CurrentObject as AgreementInvoiceGenerationHelper;
                        if (helper.FromDate == default || helper.ToDate == default || helper.Agreement == null)
                        {
                            args.Cancel = true;
                            XtraMessageBox.Show("Please fill in all required fields!", "Validation Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        }
                    };

                    return new CustomizeTypeBase(view, ObjectSpace);
                },
                (e, _) =>
                {
                    string noDebtMessage = "No outstanding debt found for the specified dates.";
                    var os = ObjectSpace as XPObjectSpace ?? throw new InvalidOperationException();
                    var request = e.PopupWindowViewCurrentObject as AgreementInvoiceGenerationHelper ?? throw new InvalidOperationException();
                    var agreement = (View.ObjectSpace as XPObjectSpace).GetObjectByKey<Health_Agreement>(request.Agreement.ID);

                    var policies = GetPolicies(agreement, request.FromDate, request.ToDate);

                    if (policies.Count == 0)
                    {
                        XtraMessageBox.Show(noDebtMessage, "Invoice Generation", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                    else
                    {
                        var invoices = InvoiceCreationLogic.CreateInvoices(policies, request.FromDate, request.ToDate, false, InvoiceGenerationTypeEnum.Manual, isHealth: true)
                            .ToList();

                        if (!invoices.Any())
                        {
                            XtraMessageBox.Show(noDebtMessage, "Invoice Generation", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        }
                        else
                        {
                            foreach (var i in invoices)
                            {
                                var invoiceBase = new InvoiceBase(os.Session, i);
                                os.CommitChanges();
                            }
                        }
                    }
                }
            );
        }

        private List<InsurancePackageCore> GetPolicies(Health_Agreement agreement, DateTime fromDate, DateTime toDate)
        {
            var policies = agreement.HealthPackagesCollection.WhereExpiredOnIsNull(w =>
                        w.PolicyIsValid &&
                        w.License.IsPackage &&
                        w.SchedulesCollection.Any(a =>
                        a.InstalmentDate >= fromDate &&
                        a.InstalmentDate <= toDate
                        && (a.InstalmentAmount - a.CanceledAmount - (a.ReturnedAmount ?? 0) > 0 || (w.CancellationDate.HasValue && w.CancellationDate >= fromDate && w.CancellationDate <= toDate))
                            && !a.InvoicesCollection.Any(i => i.ExpiredOn == null)
                            && a.IsActive
                            && a.ExpiredOn == null))
                    .ToList().OfType<InsurancePackage>()
                    .Select(s => s.PackageCore)
                    .ToList();

            return policies
                     .Where(a => a.IsSuccess)
                     .Select(a => a.Value)
                     .ToList();
        }
    }

    [NonPersistent]
    public class AgreementInvoiceGenerationHelper : XPLiteObject
    {
        public AgreementInvoiceGenerationHelper(Session session) : base(session) { }

        [XafDisplayName("From Date")]
        [RuleRequiredField]
        public DateTime FromDate { get; set; }

        [XafDisplayName("To Date")]
        [RuleRequiredField]
        public DateTime ToDate { get; set; }

        [XafDisplayName("Agreement")]
        [RuleRequiredField]
        public Health_Agreement Agreement { get; set; }
    }
}