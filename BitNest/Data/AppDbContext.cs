using BitNest.Models;
using Microsoft.EntityFrameworkCore;

namespace BitNest.Data;

public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) {}

    public DbSet<FileMetadata> Files { get; set; }
    public DbSet<User> Users { get; set; }
    public DbSet<RefreshSession> RefreshSessions { get; set; }
    public DbSet<Collection> Collections { get; set; }
    public DbSet<CollectionFile> CollectionFiles { get; set; }
    public DbSet<CollectionPermission> CollectionPermissions { get; set; }
    public DbSet<UploadSlotCollection> UploadSlotCollections { get; set; }
    public DbSet<SharepointLink> SharepointLinks { get; set; }
    public DbSet<UploadSlotOwner> UploadSlotOwners { get; set; }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<FileMetadata>()
            .HasKey(x => x.Id);
        modelBuilder.Entity<FileMetadata>().HasIndex(x => x.IncomingUploadId).IsUnique();
        modelBuilder.Entity<UploadSlotOwner>().HasOne<User>().WithMany()
            .HasForeignKey(x => x.OwnerUserId).OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<FileMetadata>()
            .HasIndex(x => x.ContentHash);
        modelBuilder.Entity<FileMetadata>()
            .Property(x => x.ContentHash)
            .HasMaxLength(64);

        modelBuilder.Entity<User>()
            .HasIndex(x => x.NormalizedUsername)
            .IsUnique();

        modelBuilder.Entity<RefreshSession>()
            .HasOne(x => x.User)
            .WithMany(x => x.RefreshSessions)
            .HasForeignKey(x => x.UserId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<RefreshSession>()
            .HasIndex(x => new { x.UserId, x.ExpiresAt });

        modelBuilder.Entity<RefreshSession>()
            .HasIndex(x => x.TokenHash)
            .IsUnique();

        modelBuilder.Entity<FileMetadata>()
            .HasOne(x => x.OwnerUser)
            .WithMany(x => x.OwnedFiles)
            .HasForeignKey(x => x.OwnerUserId)
            .OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<Collection>(entity =>
        {
            entity.Property(x => x.Name).HasMaxLength(Collection.MaxNameLength);
            entity.HasIndex(x => x.CreatedByUserId);
            entity.HasOne(x => x.CreatedBy).WithMany()
                .HasForeignKey(x => x.CreatedByUserId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<CollectionFile>(entity =>
        {
            entity.HasKey(x => new { x.CollectionId, x.FileId });
            entity.HasIndex(x => x.FileId);
            entity.HasOne(x => x.Collection).WithMany(x => x.Files)
                .HasForeignKey(x => x.CollectionId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(x => x.File).WithMany(x => x.Collections)
                .HasForeignKey(x => x.FileId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<User>().WithMany()
                .HasForeignKey(x => x.AddedByUserId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<CollectionPermission>(entity =>
        {
            entity.HasKey(x => new { x.CollectionId, x.UserId });
            entity.HasIndex(x => x.UserId);
            entity.HasOne(x => x.Collection).WithMany(x => x.Permissions)
                .HasForeignKey(x => x.CollectionId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(x => x.User).WithMany()
                .HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<UploadSlotCollection>(entity =>
        {
            entity.HasKey(x => new { x.UploadSlotOwnerId, x.CollectionId });
            entity.HasOne<UploadSlotOwner>().WithMany()
                .HasForeignKey(x => x.UploadSlotOwnerId).OnDelete(DeleteBehavior.Cascade);
            // A deleted collection silently drops out of the upload slots that targeted it.
            entity.HasOne(x => x.Collection).WithMany()
                .HasForeignKey(x => x.CollectionId).OnDelete(DeleteBehavior.Cascade);
        });

        // SharepointLink configuration
        modelBuilder.Entity<SharepointLink>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.TokenHash).IsUnique();
            entity.HasIndex(e => new { e.CreatedByUserId, e.RevokedAt, e.ExpiresAt });
            
            entity.HasOne(e => e.File)
                .WithMany()
                .HasForeignKey(e => e.FileId)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Cascade);  // File deleted → links deleted

            entity.Property(e => e.LinkType).HasDefaultValue(LinkType.Download);
            entity.Property(e => e.UploadCount).HasDefaultValue(0);
            
            entity.HasOne(e => e.CreatedBy)
                .WithMany()
                .HasForeignKey(e => e.CreatedByUserId)
                .OnDelete(DeleteBehavior.Restrict);  // Prevent user deletion if links exist
        });

        base.OnModelCreating(modelBuilder);
    }
}
