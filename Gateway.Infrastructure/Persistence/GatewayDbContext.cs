using Gateway.Domain;
using Microsoft.EntityFrameworkCore;

namespace Gateway.Infrastructure.Persistence;

public sealed class GatewayDbContext(DbContextOptions<GatewayDbContext> options) : DbContext(options)
{
    public DbSet<Merchant> Merchants => Set<Merchant>();

    public DbSet<PaymentSession> PaymentSessions => Set<PaymentSession>();

    public DbSet<IdempotencyKey> IdempotencyKeys => Set<IdempotencyKey>();

    public DbSet<PaymentEvent> PaymentEvents => Set<PaymentEvent>();

    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    public DbSet<LedgerEntry> LedgerEntries => Set<LedgerEntry>();

    public DbSet<WebhookEvent> WebhookEvents => Set<WebhookEvent>();

    public DbSet<WebhookAttempt> WebhookAttempts => Set<WebhookAttempt>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("public");

        modelBuilder.Entity<Merchant>(entity =>
        {
            entity.ToTable("merchants");
            entity.HasKey(merchant => merchant.Id);
            entity.Property(merchant => merchant.Id).HasColumnName("id").HasMaxLength(64);
            entity.Property(merchant => merchant.Name).HasColumnName("name").HasMaxLength(128).IsRequired();
            entity.Property(merchant => merchant.ApiKeyHash).HasColumnName("api_key_hash").HasMaxLength(128).IsRequired();
            entity.Property(merchant => merchant.WebhookUrl).HasColumnName("webhook_url").HasMaxLength(512).IsRequired();
            entity.Property(merchant => merchant.WebhookSecretEncrypted).HasColumnName("webhook_secret_encrypted").IsRequired();
            entity.Property(merchant => merchant.CreatedAt).HasColumnName("created_at");
            entity.HasIndex(merchant => merchant.ApiKeyHash).IsUnique();
        });

        modelBuilder.Entity<PaymentSession>(entity =>
        {
            entity.ToTable("payment_sessions");
            entity.HasKey(session => session.Id);
            entity.Property(session => session.Id).HasColumnName("id").HasMaxLength(64);
            entity.Property(session => session.MerchantId).HasColumnName("merchant_id").HasMaxLength(64).IsRequired();
            entity.Property(session => session.MerchantOrderId).HasColumnName("merchant_order_id").HasMaxLength(64).IsRequired();
            entity.Property(session => session.Amount).HasColumnName("amount").HasColumnType("bigint");
            entity.Property(session => session.Currency).HasColumnName("currency").HasMaxLength(3).IsRequired();
            entity.Property(session => session.Status)
                .HasColumnName("status")
                .HasMaxLength(32)
                .HasConversion<string>()
                .IsRequired();
            entity.Property(session => session.CheckoutToken).HasColumnName("checkout_token").HasMaxLength(128).IsRequired();
            entity.Property(session => session.ReturnUrl).HasColumnName("return_url").HasMaxLength(512).IsRequired();
            entity.Property(session => session.PayerAccount).HasColumnName("payer_account").HasMaxLength(32);
            entity.Property(session => session.ExpiresAt).HasColumnName("expires_at");
            entity.Property(session => session.NextInquiryAt).HasColumnName("next_inquiry_at");
            entity.Property(session => session.InquiryCount).HasColumnName("inquiry_count").HasDefaultValue(0);
            entity.Property(session => session.CreatedAt).HasColumnName("created_at");
            entity.HasIndex(session => session.CheckoutToken).IsUnique();
            entity.HasOne<Merchant>()
                .WithMany()
                .HasForeignKey(session => session.MerchantId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<IdempotencyKey>(entity =>
        {
            entity.ToTable("idempotency_keys");
            entity.HasKey(key => new { key.MerchantId, key.Key });
            entity.Property(key => key.MerchantId).HasColumnName("merchant_id").HasMaxLength(64);
            entity.Property(key => key.Key).HasColumnName("key").HasMaxLength(128);
            entity.Property(key => key.RequestHash).HasColumnName("request_hash").HasMaxLength(64).IsRequired();
            entity.Property(key => key.ResponseStatus).HasColumnName("response_status");
            entity.Property(key => key.ResponseBody).HasColumnName("response_body").IsRequired();
            entity.Property(key => key.PaymentSessionId).HasColumnName("payment_session_id").HasMaxLength(64).IsRequired();
            entity.Property(key => key.CreatedAt).HasColumnName("created_at");
            entity.HasOne<Merchant>()
                .WithMany()
                .HasForeignKey(key => key.MerchantId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PaymentSession>()
                .WithMany()
                .HasForeignKey(key => key.PaymentSessionId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<PaymentEvent>(entity =>
        {
            entity.ToTable("payment_events");
            entity.HasKey(paymentEvent => paymentEvent.Id);
            entity.Property(paymentEvent => paymentEvent.Id).HasColumnName("id").HasMaxLength(64);
            entity.Property(paymentEvent => paymentEvent.PaymentId).HasColumnName("payment_id").HasMaxLength(64).IsRequired();
            entity.Property(paymentEvent => paymentEvent.FromStatus)
                .HasColumnName("from_status")
                .HasMaxLength(32)
                .HasConversion<string>();
            entity.Property(paymentEvent => paymentEvent.ToStatus)
                .HasColumnName("to_status")
                .HasMaxLength(32)
                .HasConversion<string>()
                .IsRequired();
            entity.Property(paymentEvent => paymentEvent.CreatedAt).HasColumnName("created_at");
            entity.HasOne<PaymentSession>()
                .WithMany()
                .HasForeignKey(paymentEvent => paymentEvent.PaymentId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<OutboxMessage>(entity =>
        {
            entity.ToTable("outbox_messages");
            entity.HasKey(message => message.Id);
            entity.Property(message => message.Id).HasColumnName("id").HasMaxLength(64);
            entity.Property(message => message.Topic).HasColumnName("topic").HasMaxLength(128).IsRequired();
            entity.Property(message => message.MessageKey).HasColumnName("message_key").HasMaxLength(128).IsRequired();
            entity.Property(message => message.Payload).HasColumnName("payload").HasColumnType("jsonb").IsRequired();
            entity.Property(message => message.CreatedAt).HasColumnName("created_at");
            entity.Property(message => message.PublishedAt).HasColumnName("published_at");
            // The publisher only scans pending rows, so keep the index limited to them.
            entity.HasIndex(message => new { message.CreatedAt, message.Id })
                .HasDatabaseName("IX_outbox_messages_pending")
                .HasFilter("published_at IS NULL");
        });

        modelBuilder.Entity<LedgerEntry>(entity =>
        {
            entity.ToTable("ledger_entries", table =>
            {
                table.HasCheckConstraint("CK_ledger_entries_amount", "amount > 0");
                table.HasCheckConstraint("CK_ledger_entries_direction", "direction IN ('DEBIT', 'CREDIT')");
            });
            entity.HasKey(entry => entry.Id);
            entity.Property(entry => entry.Id).HasColumnName("id").HasMaxLength(64);
            entity.Property(entry => entry.PaymentId).HasColumnName("payment_id").HasMaxLength(64).IsRequired();
            entity.Property(entry => entry.Account).HasColumnName("account").HasMaxLength(64).IsRequired();
            entity.Property(entry => entry.Direction)
                .HasColumnName("direction")
                .HasMaxLength(16)
                .HasConversion<string>()
                .IsRequired();
            entity.Property(entry => entry.Amount).HasColumnName("amount").HasColumnType("bigint");
            entity.Property(entry => entry.CreatedAt).HasColumnName("created_at");
            entity.HasIndex(entry => new { entry.PaymentId, entry.Account }).IsUnique();
            entity.HasOne<PaymentSession>()
                .WithMany()
                .HasForeignKey(entry => entry.PaymentId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<WebhookEvent>(entity =>
        {
            entity.ToTable("webhook_events");
            entity.HasKey(webhookEvent => webhookEvent.Id);
            entity.Property(webhookEvent => webhookEvent.Id).HasColumnName("id").HasMaxLength(64);
            entity.Property(webhookEvent => webhookEvent.PaymentId).HasColumnName("payment_id").HasMaxLength(64).IsRequired();
            entity.Property(webhookEvent => webhookEvent.Type).HasColumnName("type").HasMaxLength(64).IsRequired();
            entity.Property(webhookEvent => webhookEvent.Payload).HasColumnName("payload").HasColumnType("text").IsRequired();
            entity.Property(webhookEvent => webhookEvent.Status)
                .HasColumnName("status")
                .HasMaxLength(32)
                .HasConversion<string>()
                .IsRequired();
            entity.Property(webhookEvent => webhookEvent.CreatedAt).HasColumnName("created_at");
            entity.HasIndex(webhookEvent => new { webhookEvent.PaymentId, webhookEvent.Type }).IsUnique();
            entity.HasOne<PaymentSession>()
                .WithMany()
                .HasForeignKey(webhookEvent => webhookEvent.PaymentId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<WebhookAttempt>(entity =>
        {
            entity.ToTable("webhook_attempts");
            entity.HasKey(attempt => attempt.Id);
            entity.Property(attempt => attempt.Id).HasColumnName("id").HasMaxLength(64);
            entity.Property(attempt => attempt.EventId).HasColumnName("event_id").HasMaxLength(64).IsRequired();
            entity.Property(attempt => attempt.AttemptNo).HasColumnName("attempt_no");
            entity.Property(attempt => attempt.HttpStatus).HasColumnName("http_status");
            entity.Property(attempt => attempt.Error).HasColumnName("error").HasMaxLength(256);
            entity.Property(attempt => attempt.CreatedAt).HasColumnName("created_at");
            entity.HasIndex(attempt => new { attempt.EventId, attempt.AttemptNo }).IsUnique();
            entity.HasOne<WebhookEvent>()
                .WithMany()
                .HasForeignKey(attempt => attempt.EventId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        base.OnModelCreating(modelBuilder);
    }
}
