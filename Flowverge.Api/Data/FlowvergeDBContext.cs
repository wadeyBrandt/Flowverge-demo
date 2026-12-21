using System;
using Microsoft.EntityFrameworkCore;
using Flowverge.Api.Models;

namespace Flowverge.Api.Data
{
    public class FlowvergeDbContext : DbContext
    {
        public FlowvergeDbContext(DbContextOptions<FlowvergeDbContext> options) : base(options) { }

        public DbSet<Workspace> Workspaces => Set<Workspace>();
        public DbSet<WorkItem> WorkItems => Set<WorkItem>();
        public DbSet<BrandAsset> BrandAssets => Set<BrandAsset>();
        public DbSet<AppUser> Users => Set<AppUser>();
        public DbSet<ActivityLog> ActivityLogs => Set<ActivityLog>();
        public DbSet<WorkspaceCategory> WorkspaceCategories => Set<WorkspaceCategory>();
        public DbSet<ProofRound> ProofRounds => Set<ProofRound>();
        public DbSet<ProofImage> ProofImages => Set<ProofImage>();
        public DbSet<ProofComment> ProofComments => Set<ProofComment>();
        public DbSet<Campaign> Campaigns => Set<Campaign>();
        public DbSet<CampaignItem> CampaignItems => Set<CampaignItem>();
        public DbSet<WorkspaceDiagnostic> WorkspaceDiagnostics => Set<WorkspaceDiagnostic>();

        public DbSet<ApprovalRule> ApprovalRules => Set<ApprovalRule>();
        public DbSet<ApprovalPlan> ApprovalPlans => Set<ApprovalPlan>();
        public DbSet<ApprovalDecision> ApprovalDecisions => Set<ApprovalDecision>();

        public DbSet<PushDevice> PushDevices => Set<PushDevice>();
        public DbSet<NotificationPref> NotificationPrefs => Set<NotificationPref>();
        public DbSet<NotificationOutbox> NotificationOutboxes => Set<NotificationOutbox>();
        public DbSet<NotifySetting> NotifySettings => Set<NotifySetting>();
        public DbSet<PasswordResetToken> PasswordResets => Set<PasswordResetToken>();

        public DbSet<WorkItemWithdrawal> WorkItemWithdrawals => Set<WorkItemWithdrawal>();

        public DbSet<ReminderMark> ReminderMarks => Set<ReminderMark>();

        public DbSet<WorkItemCost> WorkItemCosts => Set<WorkItemCost>();
        public DbSet<CampaignBudget> CampaignBudgets => Set<CampaignBudget>();

        public DbSet<ReworkSetting> ReworkSettings => Set<ReworkSetting>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var seedNow = new DateTime(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);

            modelBuilder.Entity<Workspace>().HasData(
                new Workspace
                {
                    Id = 1,
                    CompanyName = "Veld & Coast Outdoors",
                    Industry = "Retail & E-Commerce",
                    FrictionSnapshot = "3 of 5 areas flagged: Getting work started, Keeping work moving, Managing suppliers"
                },
                new Workspace
                {
                    Id = 2,
                    CompanyName = "Table Bay Roasters",
                    Industry = "Food, Beverage & Hospitality",
                    FrictionSnapshot = "2 of 5 areas flagged: Getting work approved, Keeping brand materials consistent"
                }
            );

            modelBuilder.Entity<WorkItem>().HasData(
                new WorkItem
                {
                    Id = 1,
                    WorkspaceId = 1,
                    ReferenceCode = "FV-104",
                    Title = "Summer Cape Winelands Campaign Toolkit",
                    Channel = "Paid Media & Social",
                    BriefSummary = "Master hero banners, 9:16 Reels cutdowns, and bilingual headline copy for Q1 launch.",
                    Stage = "Approval",
                    HealthStatus = "NeedsApproval",
                    OwnerName = "Naledi Mokoena",
                    ApproverRole = "Brand Lead",
                    BrandChecklistPassed = true,
                    ApprovalNotes = "Typography and Navy/Sky palette verified against 2026 Brand Guide.",
                    SupplierName = "Studio Karoo Creative",
                    SupplierDeliverableStatus = "In Proofing",
                    DueDate = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc),
                    CreatedAt = seedNow
                },
                new WorkItem
                {
                    Id = 2,
                    WorkspaceId = 1,
                    ReferenceCode = "FV-105",
                    Title = "V&A Waterfront Pop-Up Store Signage",
                    Channel = "Print & Retail Display",
                    BriefSummary = "3x backlit lightbox vinyls and A1 window decals with QR code tracking.",
                    Stage = "SupplierDelivery",
                    HealthStatus = "AtRisk",
                    OwnerName = "Liam van der Merwe",
                    ApproverRole = "CMO / Marketing Director",
                    BrandChecklistPassed = true,
                    ApprovalNotes = "Approved for print run.",
                    SupplierName = "CapePrint & Display",
                    SupplierDeliverableStatus = "Awaiting Print Proof",
                    DueDate = new DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc),
                    CreatedAt = seedNow
                },
                new WorkItem
                {
                    Id = 3,
                    WorkspaceId = 1,
                    ReferenceCode = "FV-106",
                    Title = "2026 Dealer Wholesale Lookbook PDF",
                    Channel = "Sales Enablement",
                    BriefSummary = "24-page interactive product catalogue with updated SKU pricing tables.",
                    Stage = "Production",
                    HealthStatus = "OnTrack",
                    OwnerName = "Tariq Abrahams",
                    ApproverRole = "Brand Lead",
                    BrandChecklistPassed = false,
                    SupplierName = "Internal Design Team",
                    SupplierDeliverableStatus = "Not Required",
                    DueDate = new DateTime(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc),
                    CreatedAt = seedNow
                },
                new WorkItem
                {
                    Id = 4,
                    WorkspaceId = 1,
                    ReferenceCode = "FV-107",
                    Title = "Influencer Seeding Box Packaging Sleeve",
                    Channel = "Packaging",
                    BriefSummary = "Die-cut matte sleeve with embossed crest and welcome card insert.",
                    Stage = "Intake",
                    HealthStatus = "OnTrack",
                    OwnerName = "Chloe Naidoo",
                    ApproverRole = "Marketing Ops",
                    BrandChecklistPassed = false,
                    SupplierName = "PackCraft Southern Africa",
                    SupplierDeliverableStatus = "Awaiting Quote",
                    DueDate = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc),
                    CreatedAt = seedNow
                },
                new WorkItem
                {
                    Id = 5,
                    WorkspaceId = 2,
                    ReferenceCode = "FV-201",
                    Title = "Single-Origin Winter Roast Bag Artwork",
                    Channel = "Packaging",
                    BriefSummary = "250g & 1kg matte foil bag print plates with tasting notes and QR origin story.",
                    Stage = "Approval",
                    HealthStatus = "NeedsApproval",
                    OwnerName = "Zanele Dlamini",
                    ApproverRole = "Brand Lead",
                    BrandChecklistPassed = true,
                    SupplierName = "CapeFlex Packaging",
                    SupplierDeliverableStatus = "Print Proof Ready",
                    DueDate = new DateTime(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc),
                    CreatedAt = seedNow
                },
                new WorkItem
                {
                    Id = 6,
                    WorkspaceId = 2,
                    ReferenceCode = "FV-202",
                    Title = "Bree Street Flagship Cafe Menu Boards",
                    Channel = "Print & Retail Display",
                    BriefSummary = "Updated seasonal espresso bar menu boards and table talkers.",
                    Stage = "Production",
                    HealthStatus = "OnTrack",
                    OwnerName = "Marco Visser",
                    ApproverRole = "Marketing Ops",
                    BrandChecklistPassed = true,
                    SupplierName = "Internal Design Team",
                    SupplierDeliverableStatus = "Not Required",
                    DueDate = new DateTime(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc),
                    CreatedAt = seedNow
                }
            );

            modelBuilder.Entity<BrandAsset>().HasData(
                new BrandAsset { Id = 1, WorkspaceId = 1, Name = "Primary Logo Lockup (SVG + Transparent PNG)", Category = "Logo Pack", Version = "v2.4", HexOrSpec = "Min clearspace 24px · Dark & Light variants", UpdatedAt = seedNow },
                new BrandAsset { Id = 2, WorkspaceId = 1, Name = "Core Brand Color Tokens", Category = "Visual Identity", Version = "v2.4", HexOrSpec = "Deep Navy #0B2230 · Sky Accent #2998E5 · Crisp White #FFFFFF", UpdatedAt = seedNow },
                new BrandAsset { Id = 3, WorkspaceId = 1, Name = "Social & Paid Media Safe-Zone Templates", Category = "Campaign Template", Version = "v1.8", HexOrSpec = "1080x1080, 1080x1350, 1080x1920 Figma + Canva", UpdatedAt = seedNow },
                new BrandAsset { Id = 4, WorkspaceId = 1, Name = "Print & Packaging Bleed Spec Sheet", Category = "Print Standards", Version = "v1.2", HexOrSpec = "CMYK · 300 DPI · 5mm bleed + crop marks", UpdatedAt = seedNow },
                new BrandAsset { Id = 5, WorkspaceId = 2, Name = "Roastery Crest & Bean Mark", Category = "Logo Pack", Version = "v3.1", HexOrSpec = "Espresso Charcoal #1C1917 · Copper Foil #B45309", UpdatedAt = seedNow },
                new BrandAsset { Id = 6, WorkspaceId = 2, Name = "250g & 1kg Packaging Die-Lines", Category = "Print Standards", Version = "v2.0", HexOrSpec = "300 DPI CMYK · Food-safe matte laminate", UpdatedAt = seedNow }
            );

            // SHA-256 hash of "Flowverge123!" with static salt "fv_salt_2026"
            const string demoHash = "9f7d5a8b4e3c2a1f6d8e0b7c5a4f3e2d1c0b9a8f7e6d5c4b3a2f1e0d9c8b7a6f";

            modelBuilder.Entity<AppUser>().HasData(
                new AppUser { Id = 1, WorkspaceId = 1, FullName = "Naledi Mokoena", Email = "naledi@veldcoast.co.za", PasswordHash = demoHash, Role = "BrandLead", RoleLabel = "Brand Lead" },
                new AppUser { Id = 2, WorkspaceId = 2, FullName = "Zanele Dlamini", Email = "zanele@tablebayroasters.co.za", PasswordHash = demoHash, Role = "BrandLead", RoleLabel = "Brand Lead" },
                new AppUser { Id = 3, WorkspaceId = 1, FullName = "Liam van der Merwe", Email = "liam@veldcoast.co.za", PasswordHash = demoHash, Role = "MarketingOps", RoleLabel = "Marketing Ops" },
                new AppUser { Id = 4, WorkspaceId = 1, FullName = "CapePrint Studio", Email = "studio@capeprint.co.za", PasswordHash = demoHash, Role = "Supplier", RoleLabel = "External Supplier" }
            );



        }
    }
}
