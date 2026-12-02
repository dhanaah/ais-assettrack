// Page list and menu groups - kept apart from App so Search and App can both read it at load time. Developed by RYZ Systems
import type { Me } from './App';

// [page, label, hint, permissions (any one opens the page; none = everyone), menu group]
export const TABS: [string, string, string, string[] | undefined, string][] = [
  ['dash', 'Dashboard', 'Pallet position, customer holding and live activity', undefined, 'Dashboard'],
  ['gcs', 'GCS inbox · PDI match', 'Open GCS with Bench trip, PDI result and loading', ['INTEGRATION_CONFIG', 'REPORTS_ALL', 'LOGISTICS_APPROVE', 'CHALLAN_REQUEST', 'PDI_CHECK', 'REPORTS_PLANT'], 'Dispatch'],
  ['picklists', 'Pick lists', 'Bench / GCS / empty-return pick lists, challan, approval, documents', undefined, 'Dispatch'],
  ['pdi', 'PDI status', 'QA results per LPN and the EBS transfers', undefined, 'Dispatch'],
  ['pallets', 'Pallets', 'Find any pallet - click one to see its timeline', undefined, 'Pallets'],
  ['timeline', 'Pallet timeline', 'Every movement of one pallet, newest first', undefined, 'Pallets'],
  ['zones', 'Zones (in plant)', 'Loaded / empty pallets per zone of a plant', undefined, 'Pallets'],
  ['position', 'Plant position', 'Where are our pallets - home, other plants, customers', undefined, 'Pallets'],
  ['misses', 'Missed scans', 'Skipped scan points and who should have scanned', undefined, 'Pallets'],
  ['stock', 'WMS stock & LPN', 'Stock age, upload, reservations, LPN search', undefined, 'Stock'],
  ['blankets', 'Blanket & sub-inv', 'Blanket orders (SO master) and sub-inventory rules', undefined, 'Stock'],
  ['slips', 'Return slips', 'Empty pallets back from customers', undefined, 'Returns'],
  ['gate', 'Gate inward register', 'Every vehicle bringing pallets in', undefined, 'Returns'],
  ['reminders', 'Customer reminders', 'Overdue-pallet emails to customers', undefined, 'Returns'],
  ['live', 'Live transactions', 'Every HHT scan within 10 seconds', ['REPORTS_PLANT', 'REPORTS_ALL'], 'Monitor'],
  ['tower', 'Plant control tower', 'Every plant on one screen', ['REPORTS_PLANT', 'REPORTS_ALL'], 'Monitor'],
  ['sync', 'Sync monitor', 'HHT devices, rejected events, EBS integration queue', ['AUDIT_LOG', 'REPORTS_ALL', 'PLANT_USERS_ADMIN'], 'Monitor'],
  ['reports', 'Reports', 'Excel exports, overdue, tags, daily exception report', ['REPORTS_PLANT', 'REPORTS_ALL'], 'Audit'],
  ['activity', 'Activity log', 'Every action - web, HHT, external, system', ['AUDIT_LOG', 'REPORTS_ALL', 'PLANT_USERS_ADMIN', 'REPORTS_PLANT'], 'Audit'],
  ['audit', 'Audit log', 'Changes with old and new values', ['AUDIT_LOG'], 'Audit'],
  ['masters', 'Masters', 'Plants, customers, transporters, pallet types, tag rolls', ['GLOBAL_MASTERS', 'TRANSPORTER_MASTER', 'TAG_SERIES', 'PLANT_USERS_ADMIN', 'INTEGRATION_CONFIG'], 'Admin'],
  ['users', 'Users', 'Users, roles, unlock', ['PLANT_USERS_ADMIN', 'USER_ADMIN', 'INTEGRATION_CONFIG'], 'Admin'],
  ['bench', 'Dispatch Bench link', 'How AssetTrack reads the Dispatch Planning Bench', ['INTEGRATION_CONFIG', 'REPORTS_ALL'], 'Admin'],
  ['gcsset', 'GCS inbox settings', 'FTP server and folder per plant for GCS files', ['INTEGRATION_CONFIG', 'REPORTS_ALL', 'LOGISTICS_APPROVE'], 'Admin'],
];
export const canOpen = (me: Me, t: (typeof TABS)[number]) => !t[3] || t[3].some(p => me.perms.includes(p));
