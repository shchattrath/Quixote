import { ChevronDown, ChevronRight } from "lucide-react";
import { useState, type ReactNode } from "react";

export interface SidebarSectionProps {
  id: string;
  title: string;
  icon?: ReactNode;
  badge?: string | number | null;
  defaultOpen?: boolean;
  actions?: ReactNode;
  children: ReactNode;
}

export function SidebarSection({
  id,
  title,
  icon,
  badge,
  defaultOpen = true,
  actions,
  children,
}: SidebarSectionProps) {
  const [isOpen, setIsOpen] = useState(defaultOpen);
  const contentId = `sidebar-section-content-${id}`;

  const toggle = () => setIsOpen((prev) => !prev);

  return (
    <section className="sidebar-section" data-testid={`sidebar-section-${id}`}>
      <div className="sidebar-section-header">
        <button
          type="button"
          className="sidebar-section-toggle"
          data-testid={`sidebar-section-toggle-${id}`}
          aria-expanded={isOpen}
          aria-controls={contentId}
          onClick={toggle}
        >
          <span className="sidebar-section-chevron" aria-hidden="true">
            {isOpen ? <ChevronDown size={13} /> : <ChevronRight size={13} />}
          </span>
          {icon && (
            <span className="sidebar-section-icon" aria-hidden="true">
              {icon}
            </span>
          )}
          <span className="sidebar-section-title">{title}</span>
          {badge !== undefined && badge !== null && badge !== "" && (
            <span className="sidebar-section-badge">{badge}</span>
          )}
        </button>
        {actions && <div className="sidebar-section-actions">{actions}</div>}
      </div>

      {isOpen && (
        <div id={contentId} className="sidebar-section-body" data-testid={`sidebar-section-body-${id}`}>
          {children}
        </div>
      )}
    </section>
  );
}
