# LanSync — End-to-End LAN Folder Sync for Windows 11

โปรแกรม Sync โฟลเดอร์ต่อโฟลเดอร์ผ่านวง LAN เดียวกัน (ไฟล์เดียวจบ `LanSync.exe` ขนาด ~114 KB ไม่ต้องลงโปรแกรมเสริม)

## ความสามารถหลัก
- **จับคู่โฟลเดอร์คนละชื่อได้** เช่น `D:\workspace` (PC) ↔ `C:\Users\me\my-workspace` (Laptop) พร้อมสแกน **subfolder ย่อยทั้งหมด**
- **ค้นหาเครื่องใน LAN อัตโนมัติ** (UDP Broadcast) หรือพิมพ์ `IP:Port` เองได้ (รองรับ Tailscale / คนละ Subnet)
- **เลือกทิศทางอิสระ** `PC ──▶ Laptop` หรือ `Laptop ──▶ PC`
- **ตารางเปรียบเทียบละเอียด** แสดงขนาด, วันเวลาแก้ไข, ส่วนต่างเวลา, และสถานะ (`Local ใหม่กว่า`, `Remote ใหม่กว่า`, `มีเฉพาะฝั่งเดียว`, `ขนาด/เนื้อหาต่างกัน`, `เหมือนกัน`)
- **เลือกได้ทั้งรายไฟล์ รายโฟลเดอร์ หรือ Replace All** พร้อม **หน้าต่าง Confirm** แจ้งเตือนชัดเจนก่อนเขียนทับ (โดยเฉพาะถ้ากำลังจะทับไฟล์ที่ใหม่กว่า)
- **ปลอดภัยสูงสุด**: โอนไฟล์แบบ Streaming + Atomic Write (`.lansync.tmp`) + ตรวจ SHA-256 ทุกไฟล์ และเลือกส่งไฟล์เก่าลง **Windows Recycle Bin** ได้
- **แก้ปัญหา Edge Cases สำคัญ**: ตรวจและชดเชย Clock Skew อัตโนมัติ, มี Ignore Rules (`node_modules`, `.git`, `venv`, ฯลฯ), เลือกโหมด Deep Compare (SHA-256) พร้อม cache, และบันทึก Sync Profiles ไว้ใช้ซ้ำได้

## วิธีใช้งาน
1. ก๊อปปี้ไฟล์ `dist\LanSync.exe` ไปไว้ทั้งบน **PC** และ **Laptop**
2. ดับเบิลคลิกเปิด `LanSync.exe` บนทั้ง 2 เครื่อง (ครั้งแรก Windows Firewall จะถามอนุญาต Private Network ให้กด **Allow**)
3. บนเครื่องที่ต้องการสั่งงาน:
   - กด **Browse...** เลือกโฟลเดอร์เครื่องนี้
   - เลือกเครื่องปลายทางจาก dropdown (หรือกรอก `IP:45778`) แล้วกด **Browse Remote...** เลือกโฟลเดอร์ปลายทาง
   - เลือกทิศทาง `PC ──▶ Laptop` หรือ `Laptop ──▶ PC`
   - กด **Compare Folders** → ติ๊กเลือกไฟล์/โฟลเดอร์ที่ต้องการ → กด **Sync Selected** และยืนยันในหน้าต่าง Confirm
4. สามารถคลิกขวาที่ไอคอน **System Tray** มุมขวาล่างเพื่อเปิดหน้าต่างใหม่หรือออกจากโปรแกรม

## การ Build ใหม่จาก Source Code
```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```
จะได้ไฟล์ `dist\LanSync.exe` ทันทีโดยใช้ C# Compiler ที่ติดมากับ Windows 11 (ไม่ต้องติดตั้ง SDK เพิ่ม)
